using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetLaneRowsTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 13, 22, 0, DateTimeKind.Utc);

    [Fact]
    public void EngineComesFromTheReportAndNotFromTheSlotName()
    {
        // The real reporter ran this Claude lane in a slot named codex-5.
        var model = Build([Preview("codex-5", "nightfix7473c", "claude", 7473, 3585)], [Card(3585)]);

        var row = Assert.Single(Rows(model));
        Assert.Equal("nightfix7473c", row.LaneName);
        Assert.Equal("codex-5", row.SlotId);
        Assert.Equal("Claude", row.Engine);
        Assert.Equal("claude", row.EngineColor);
        Assert.Equal(7473, row.PullNumber);
        Assert.Equal(3585, row.TaskId);
        Assert.Equal("Card 3585", row.TaskTitle);
        Assert.Equal("Claude", Assert.Single(model.LiveStrip).Engine);
        Assert.Equal("Claude", Assert.Single(Tiles(model), t => t.TaskId == 3585).Engine);
    }

    [Fact]
    public void LanesOnOneCardKeepTheirOwnRowsAndAreMarkedShared()
    {
        var model = Build(
        [
            Preview("claude-1", "nightfix7439d", "claude", 7439, 3449),
            Preview("codex-7", "nightrev7443d", "codex", 7443, 3449),
            Preview("claude-3", "nightfix7444d", "claude", 7444, 3552)
        ], [Card(3449), Card(3552)], leases: [Lease(3449, "codex-7", "Codex")]);

        var rows = Rows(model);
        Assert.Equal(["nightfix7439d", "nightfix7444d", "nightrev7443d"], rows.Select(r => r.LaneName));
        Assert.Equal([3449, 3552, 3449], rows.Select(r => r.TaskId!.Value));
        Assert.Equal([7439, 7444, 7443], rows.Select(r => r.PullNumber!.Value));
        Assert.Equal([true, false, true], rows.Select(r => r.SharedCard));
        Assert.Equal(3, model.RunningLanes());
    }

    [Fact]
    public void ALaneWithNoCardSaysSoInsteadOfBorrowingOne()
    {
        // Every known source of a wrong guess is present: the stored card, the PC heartbeat card and an old claim.
        var claimed = Card(3552);
        claimed.Assignee = "T00FJLE · Claude · claude-1";
        var preview = Preview("claude-1", "nightfix7473c", "claude", 7473, null) with { TaskId = 3552 };
        var machine = Machine() with { CurrentCardId = 3552, WorktreeBranch = "claude-1" };
        var model = Build([preview], [claimed], machine);

        var row = Assert.Single(Rows(model));
        Assert.Null(row.TaskId);
        Assert.Equal(7473, row.PullNumber);
        var bot = Assert.Single(model.LiveStrip);
        Assert.Null(bot.TaskId);
        var tile = Assert.Single(Tiles(model), t => t.TaskId is null);
        Assert.Equal("PR #7473 · fix/lane-nightfix7473c", tile.Title);
        Assert.True(tile.CanLink);
    }

    [Fact]
    public void ProcessCountsDoNotInventLanesOnAPcThatReportsLanes()
    {
        var model = Build([Preview("codex-9", "nightrev1", "codex", 10, null)], [],
            Machine() with { ClaudeRuns = 4, CodexRuns = 2 });

        Assert.Equal("codex-9", Assert.Single(model.LiveStrip).LaneId);
        Assert.Single(Rows(model));
        Assert.Equal(5, Assert.Single(model.LanePcs).UnmatchedProcesses);
    }

    [Fact]
    public void ALaneThatChangedSlotsHasOneRowFromItsNewestReport()
    {
        var model = Build(
        [
            Preview("claude-4", "nightfix7439d", "claude", 7439, 3449, Now.AddMinutes(-2)),
            Preview("claude-3", "nightfix7439d", "claude", 7439, 3587)
        ], [Card(3449), Card(3587)], leases: [Lease(3449, "claude-4", "Claude")]);

        var row = Assert.Single(Rows(model));
        Assert.Equal("claude-3", row.SlotId);
        Assert.Equal(3587, row.TaskId);
        Assert.Equal("claude-3", Assert.Single(model.LiveStrip).LaneId);
        Assert.Equal(3587, Assert.Single(model.LiveStrip).TaskId);
        Assert.Equal(1, model.RunningLanes());
        Assert.DoesNotContain(Building(model), id => id == 3449);
        Assert.Contains(3587, Building(model));
    }

    [Fact]
    public void LateLanesTurnAmberThenLeaveAndNeverCountAsWorkingOrSharing()
    {
        var model = Build(
        [
            Preview("claude-1", "current", "claude", 1, 11),
            Preview("claude-2", "late", "claude", 2, 11, Now.AddMinutes(-5)),
            Preview("claude-3", "gone", "claude", 3, 11, Now.AddMinutes(-11))
        ], [Card(11)], Machine() with { ClaudeRuns = 3 });

        var rows = Rows(model);
        Assert.Equal(["current", "late"], rows.Select(r => r.LaneName));
        Assert.Equal([FleetLaneLight.Running, FleetLaneLight.Late], rows.Select(r => r.Light));
        Assert.Equal("No report for 5m", rows[1].Status);
        Assert.False(rows[0].SharedCard);
        Assert.Equal("claude-1", Assert.Single(model.LiveStrip).LaneId);
    }

    [Fact]
    public void OfflinePcMarksItsRecentLanesOffline()
    {
        var model = Build([Preview("claude-1", "lane", "claude", 1, null)], [],
            Machine() with { Reachable = false });
        Assert.Equal(FleetLaneLight.Offline, Assert.Single(Rows(model)).Light);
        Assert.Empty(model.LiveStrip);
    }

    [Fact]
    public void PullRequestLinksOnlyWhenTheNumberIsUnambiguous()
    {
        FleetBoardLink Link(string repo) => new($"https://github.com/acme/{repo}/pull/7", "PR #7", "open", null);
        var previews = new[] { Preview("claude-1", "a", "claude", 7, 1), Preview("claude-2", "b", "claude", 7, null) };
        var model = Build(previews, [Card(1), Card(2)],
            links: new Dictionary<int, IReadOnlyList<FleetBoardLink>> { [1] = [Link("app")], [2] = [Link("other")] });

        var rows = Rows(model);
        Assert.Equal("https://github.com/acme/app/pull/7", rows[0].PullUrl);
        Assert.Equal(7, rows[1].PullNumber);
        Assert.Null(rows[1].PullUrl);
    }

    [Fact]
    public void OlderSendersKeepARowWithoutAGuessedEngine()
    {
        var machine = Machine() with { Lanes = [new("T00-codex-1", "working"), new("T00-codex-2", "idle")] };
        var old = new FleetWorkPreviewView(1, "pc:T00FJLE", "T00-codex-1", null, "terminal",
            "PR #42 · fix/old", "plain output", null, null, false, Now, "k");
        var model = Build([old], [Card(5)], machine, [Lease(5, "leased-lane", "Claude")]);

        var rows = Rows(model);
        Assert.Equal(["leased-lane", "T00-codex-1"], rows.Select(r => r.LaneName));
        Assert.Equal("Claude", rows[0].Engine);
        Assert.Equal(5, rows[0].TaskId);
        Assert.Null(rows[1].Engine);
        Assert.Equal(42, rows[1].PullNumber);
    }

    [Fact]
    public void ParserReadsTheHeaderAndIgnoresLaneOutput()
    {
        var parsed = FleetLaneReportSet.Parse(Preview("codex-7", "nightrev1", "codex", 9, 12) with
        {
            TerminalTail = "nightrev1 | codex | PR #9 | fix/x | card #12 | SLOW: running 60 min (flag over 48 min)\r\nother | claude | PR #1 | y | card #2"
        });
        Assert.NotNull(parsed);
        Assert.Equal(("nightrev1", "Codex", 9, "fix/x", 12),
            (parsed.LaneName, parsed.Engine, parsed.PullNumber, parsed.Branch, parsed.TaskId));
        Assert.Equal(Now.AddMinutes(-60), parsed.StartedAt);
        Assert.StartsWith("SLOW:", parsed.SlowNote);

        var cut = FleetLaneReportSet.Parse(Preview("codex-7", "nightrev1", "codex", 9, 12) with { TerminalTail = "...rest of a cut tail" });
        Assert.NotNull(cut);
        // The stored card can belong to the slot's previous lane, so a cut header leaves the card unknown.
        Assert.Equal(("nightrev1", null, 9, null, false), (cut.LaneName, cut.Engine, cut.PullNumber, cut.TaskId, cut.HasHeader));

        var plain = Preview("lane", "x", "codex", 9, 12) with { SummaryText = "live", TerminalTail = "a | b\nc" };
        Assert.Null(FleetLaneReportSet.Parse(plain));
        Assert.Null(FleetLaneReportSet.Parse(plain with { SummaryText = null, TerminalTail = null }));
    }

    [Fact]
    public void LanesAppearOnlyOnTheBoardOfTheirOwnProject()
    {
        FleetWorkPreviewView[] previews =
        [
            Preview("codex-1", "byCard", "codex", 7, 11),
            Preview("codex-2", "byHeader", "codex", 8, null) with
            {
                SummaryText = "p51 byHeader PR #8", TerminalTail = "byHeader | project 51 | codex | PR #8 | fix/y | no linked card"
            },
            Preview("codex-3", "unplaced", "codex", 9, null)
        ];
        var machine = Machine() with { CodexRuns = 3, CurrentCardId = 11, WorktreeBranch = "codex-1", EngineStatus = "PR #7" };
        var cardProjects = new Dictionary<int, int> { [11] = 10 };

        var ten = Build(previews, [Card(11)], machine, machineProject: null, cardProjects: cardProjects);
        Assert.Equal("byCard", Assert.Single(Rows(ten)).LaneName);
        Assert.Equal(1, ten.RunningLanes());

        var gsd = Build(previews, [], machine, project: 51, machineProject: null, cardProjects: cardProjects);
        var row = Assert.Single(Rows(gsd));
        Assert.Equal(("byHeader", 8), (row.LaneName, row.PullNumber!.Value));
        Assert.Equal(1, gsd.RunningLanes());
        Assert.Equal("codex-2", Assert.Single(gsd.LiveStrip).LaneId);
        Assert.Equal("PR #8 · fix/y", Assert.Single(Tiles(gsd)).Title);

        var other = Build(previews, [], machine, project: 99, machineProject: null, cardProjects: cardProjects);
        AssertNoWork(other);
        // All three processes belong to lanes that report for themselves, so this board has none left to mention.
        Assert.Equal(0, Assert.Single(other.LanePcs).UnmatchedProcesses);
    }

    [Fact]
    public void LeasesAndPlainPreviewsOfAnotherProjectStayOffTheBoard()
    {
        var plain = Preview("codex-1", "x", "codex", 7, 11) with { SummaryText = "PR #7", TerminalTail = "secret work" };
        var model = Build([plain], [], Machine() with { Lanes = [new("codex-1", "working")], CodexRuns = 1 },
            [Lease(11, "codex-1", "Codex")], project: 51, machineProject: null,
            cardProjects: new Dictionary<int, int> { [11] = 10 });
        AssertNoWork(model);
    }

    [Fact]
    public void AReportingLaneKeepsAnotherLanesHeartbeat()
    {
        FleetWorkPreviewView[] previews = [Preview("codex-1", "alpha", "codex", 7, 11)];
        TaskItem[] cards = [Card(11), Card(22)];
        var heartbeat = Machine() with { CurrentCardId = 22, WorktreeBranch = "codex-2" };
        foreach (var machine in new[]
                 {
                     heartbeat,
                     heartbeat with { CodexRuns = 2, Lanes = [new("codex-1", "working"), new("codex-2", "working")] }
                 })
        {
            var model = Build(previews, cards, machine);
            Assert.Equal([("alpha", 11), ("codex-2", 22)], Rows(model).Select(r => (r.LaneName, r.TaskId!.Value)));
            Assert.Equal(2, model.RunningLanes());
            Assert.Equal([11, 22], Building(model));
        }

        // The reporting lane's own heartbeat names its branch, which identifies no other lane.
        var own = Build(previews, cards, heartbeat with { WorktreeBranch = "fix/lane-alpha" });
        Assert.Equal(11, Assert.Single(Rows(own)).TaskId);
        Assert.Equal(1, own.RunningLanes());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void AnInventoryLaneAndItsReportAreOneLane(int reportedMinutesAgo)
    {
        var model = Build([Preview("codex-5", "alpha", "claude", 7, 11, Now.AddMinutes(reportedMinutesAgo))], [Card(11)],
            Machine() with { Lanes = [new("alpha", "working")] });
        var row = Assert.Single(Rows(model));
        Assert.Equal(("alpha", "codex-5", "Claude", 11, 7),
            (row.LaneName, row.SlotId, row.Engine, row.TaskId!.Value, row.PullNumber!.Value));
        Assert.Equal(1, model.RunningLanes());
        Assert.Equal(("Claude", 11), (Assert.Single(model.LiveStrip).Engine, model.LiveStrip[0].TaskId!.Value));
        Assert.Equal([11], Building(model));
    }

    [Fact]
    public void ALeaseUnderTheLaneNameIsTheSameLaneAsItsReport()
    {
        var model = Build([Preview("codex-5", "alpha", "claude", 7, 11)], [Card(11)], leases: [Lease(11, "alpha", "Claude")]);
        Assert.Single(Rows(model));
        Assert.Single(model.LiveStrip);
        Assert.Equal(1, model.RunningLanes());
    }

    [Fact]
    public void TwoLeasesOnOneSlotAreOneLaneOnItsNewestCard()
    {
        var model = Build([], [Card(11), Card(22)],
            leases: [Lease(11, "codex-1", "Codex", -6), Lease(22, "codex-1", "Codex", -1)]);
        Assert.Equal(22, Assert.Single(Rows(model)).TaskId);
        Assert.Equal(1, model.RunningLanes());
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-5)]
    [InlineData(-11)]
    public void AReusedSlotShowsOnlyTheNewRun(int reportedMinutesAgo)
    {
        var model = Build([Preview("codex-5", "old", "claude", 7, 11, Now.AddMinutes(reportedMinutesAgo))],
            [Card(11), Card(22)], leases: [Lease(22, "codex-5", "Codex", -1)]);
        var row = Assert.Single(Rows(model));
        Assert.Equal(("Codex", 22, null), (row.Engine, row.TaskId!.Value, row.PullNumber));
        var bot = Assert.Single(model.LiveStrip);
        Assert.Equal(("Codex", 22), (bot.Engine, bot.TaskId!.Value));
        Assert.DoesNotContain("PR #7", bot.Preview.FallbackText);
        Assert.Equal([22], Building(model));
    }

    [Fact]
    public void AReportNewerThanTheLeaseOwnsTheSlotEverywhere()
    {
        var model = Build([Preview("codex-5", "new", "claude", 7, 22)], [Card(11), Card(22)],
            leases: [Lease(11, "codex-5", "Codex")]);
        Assert.Equal(22, Assert.Single(Rows(model)).TaskId);
        Assert.Equal(("Claude", 22), (Assert.Single(model.LiveStrip).Engine, model.LiveStrip[0].TaskId!.Value));
        Assert.Equal([22], Building(model));
    }

    [Fact]
    public void AMovedLaneCountsOnceAndItsOldSlotCanBeReused()
    {
        FleetWorkPreviewView[] Moved(int before, int after) =>
        [
            Preview("codex-1", "alpha", "codex", 7, 11, Now.AddMinutes(before)),
            Preview("codex-2", "alpha", "codex", 7, 22, Now.AddMinutes(after))
        ];
        TaskItem[] cards = [Card(11), Card(22), Card(33)];

        var moved = Build(Moved(-2, 0), cards, leases: [Lease(11, "codex-1", "Codex")]);
        Assert.Equal("codex-2", Assert.Single(Rows(moved)).SlotId);
        Assert.Equal("codex-2", Assert.Single(moved.LiveStrip).LaneId);
        Assert.Equal(1, moved.RunningLanes());
        Assert.Equal([22], Building(moved));

        var reused = Build(Moved(-2, 0), cards, leases: [Lease(33, "codex-1", "Claude", -1)]);
        Assert.Equal([22, 33], Rows(reused).Select(r => r.TaskId!.Value).Order());
        Assert.Equal(2, reused.RunningLanes());
        Assert.Equal([22, 33], Building(reused));

        foreach (var card in new[] { 11, 33 })
        {
            var expired = Build(Moved(-30, -20), cards, leases: [Lease(card, "codex-1", "Codex", -1)]);
            Assert.Equal(card, Assert.Single(Rows(expired)).TaskId);
            Assert.Equal(1, expired.RunningLanes());
        }
    }

    [Fact]
    public void ACutHeaderRestoresNoCardAndGuessesNoEngine()
    {
        // The store keeps the previous card when an update sends none.
        var cut = Preview("codex-5", "new", "claude", 9, null) with { TaskId = 11, TerminalTail = "tail of the output" };
        var model = Build([cut], [Card(11)]);
        var row = Assert.Single(Rows(model));
        Assert.Equal((null, null, true, 9), (row.Engine, row.TaskId, row.CardUnknown, row.PullNumber!.Value));
        var bot = Assert.Single(model.LiveStrip);
        Assert.Equal(("Unknown", "other", null), (bot.Engine, bot.EngineColor, bot.TaskId));
        var tile = Assert.Single(Tiles(model), t => t.TaskId is null);
        Assert.Equal("Running · card unknown", tile.StatusLine);

        var leased = Assert.Single(Rows(Build([cut], [Card(11), Card(22)], leases: [Lease(22, "codex-5", "Claude")])));
        Assert.Equal(("Claude", 22, 9), (leased.Engine, leased.TaskId!.Value, leased.PullNumber!.Value));
    }

    [Fact]
    public void APullRequestOfAnotherCardIsNeverLinked()
    {
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>>
        {
            [2] = [new("https://github.com/acme/unrelated/pull/7", "PR #7", "open", null)]
        };
        foreach (int? card in new int?[] { null, 1 })
        {
            var row = Assert.Single(Rows(Build([Preview("claude-1", "a", "claude", 7, card)], [Card(1), Card(2)], links: links)));
            Assert.Equal(7, row.PullNumber);
            Assert.Null(row.PullUrl);
        }

        // The same number on another card of the lane's own board is still not that lane's pull request.
        var ownBoard = Build([Preview("claude-1", "a", "claude", 7, 99)], [Card(2), Card(99)], links: links,
            project: 51, machineProject: 51, cardProjects: new Dictionary<int, int> { [2] = 51, [99] = 51 });
        var ownRow = Assert.Single(Rows(ownBoard));
        Assert.Equal((99, 7), (ownRow.TaskId!.Value, ownRow.PullNumber!.Value));
        Assert.Null(ownRow.PullUrl);
    }

    [Fact]
    public void HeartbeatAndInventoryRowsKeepTheirOwnPullRequest()
    {
        var heartbeat = Machine() with { CurrentCardId = 22, WorktreeBranch = "codex-2", EngineStatus = "PR #33" };
        Assert.Equal(33, Assert.Single(Rows(Build([], [Card(22)], heartbeat))).PullNumber);

        var inventory = Build([], [], Machine() with
        {
            EngineStatus = "PR #99", WorktreeBranch = "codex-2",
            Lanes = [new("codex-1", "working", "PR #33"), new("codex-2", "working"), new("codex-3", "working")]
        });
        Assert.Equal([33, 99, null], Rows(inventory).Select(r => r.PullNumber));

        // The sample was taken before this lease started, so its PR belongs to the slot's earlier work.
        var stale = Build([], [Card(22)], heartbeat with { SampleAt = new DateTimeOffset(Now.AddMinutes(-2)) },
            [Lease(22, "codex-2", "Codex", -1)]);
        Assert.Null(Assert.Single(Rows(stale)).PullNumber);
    }

    [Theory]
    [InlineData("other | shell | PR #oops | x")]
    [InlineData("other | shell | PR #oops | x | card #3")]
    [InlineData("other | shell | PR #5 | x")]
    [InlineData("other | claude | PR #5 | fix/x | card #3")]
    public void OutputThatLooksLikeAHeaderDoesNotOverrideTheSummary(string firstLine)
    {
        var report = FleetLaneReportSet.Parse(Preview("codex-1", "real", "codex", 42, null) with { TerminalTail = firstLine });
        Assert.NotNull(report);
        Assert.Equal(("real", null, 42, null), (report.LaneName, report.Engine, report.PullNumber, report.TaskId));
    }

    [Fact]
    public void ProjectHeadersMayLeaveOutThePullRequestOrBranch()
    {
        FleetLaneReport Read(string summary, string line) => FleetLaneReportSet.Parse(
            Preview("claude-1", "x", "claude", 1, null) with { SummaryText = summary, TerminalTail = line })!;
        var docs = Read("p51 docs", "docs | project 51 | claude | docs/x | no linked card");
        Assert.Equal((51, "docs", "Claude", null, "docs/x", null),
            (docs.ProjectId, docs.LaneName, docs.Engine, docs.PullNumber, docs.Branch, docs.TaskId));
        var bare = Read("p51 docs", "docs | project 51 | claude | card #5");
        Assert.Equal((null, 5), (bare.Branch, bare.TaskId));
        Assert.Equal((51, false), (Read("p51 docs PR #8", "cut").ProjectId, Read("p51 docs PR #8", "cut").HasHeader));
    }

    [Fact]
    public void EveryRunningLaneOnASharedCardIsMarkedAndLateOnesAreNot()
    {
        FleetWorkPreviewView late = Preview("claude-2", "late", "claude", 2, 11, Now.AddMinutes(-5));
        var one = Build([Preview("claude-1", "a", "claude", 1, 11), late], [Card(11)]);
        Assert.All(Rows(one), r => Assert.False(r.SharedCard));
        var two = Build([Preview("claude-1", "a", "claude", 1, 11), Preview("claude-3", "b", "claude", 3, 11), late], [Card(11)]);
        Assert.Equal([true, true, false], Rows(two).Select(r => r.SharedCard));
    }

    [Fact]
    public void FleetWideViewPlacesEveryLaneInOneProjectOrNone()
    {
        var placed = FleetLaneReportSet.Place(
            [Preview("a-1", "card", "claude", 1, 11), Preview("a-2", "none", "claude", 2, null)],
            [], new Dictionary<int, int> { [11] = 51 }, FleetLaneReportSet.SingleProjectMachines([("pc:T00FJLE", 10), ("pc:T00FJLE", 51)]), Now);
        Assert.Equal([("card", 51), ("none", null)], placed.Select(p => (p.Report.LaneName, p.ProjectId)));
        Assert.Equal(10, FleetLaneReportSet.SingleProjectMachines([("pc:T00FJLE", 10)])["t00fjle"]);
    }

    [Fact]
    public void ReportedEngineBeatsTheSlotNameOnACardThatNeedsAttention()
    {
        var card = Card(501);
        card.WorkerBlocked = true;
        var model = Build([Preview("claude-2", "F41", "codex", 716, 501)], [card],
            leases: [Lease(501, "claude-2", "Codex")]);

        var tile = Assert.Single(Tiles(model), t => t.TaskId == 501);
        Assert.Equal("Codex", tile.Engine);
        Assert.Equal("Codex", Assert.Single(model.LiveStrip).Engine);
        Assert.Equal("Codex", Assert.Single(Rows(model)).Engine);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(20, false)]
    public void ACardNamedOnlyInPreviewTextPlacesThePreviewOnItsOwnProject(int owner, bool shown)
    {
        var preview = new FleetWorkPreviewView(1, "pc:T00FJLE", "codex-7", null, "terminal",
            "working", "card #501 payroll", null, null, false, Now, "pc%3AT00FJLE/codex-7");
        var machine = Machine() with { Lanes = [new("codex-7", "working")] };
        var model = Build([preview], owner == 10 ? [Card(501)] : [], machine, machineProject: shown ? null : 10,
            cardProjects: new Dictionary<int, int> { [501] = owner });

        if (!shown)
        {
            // The worker is counted once, on the board that owns card 501.
            AssertNoWork(model);
            return;
        }
        var bot = Assert.Single(model.LiveStrip);
        Assert.Equal(501, bot.TaskId);
        Assert.Contains("payroll", bot.Preview.FallbackText);
    }

    private static readonly Dictionary<int, int> TwoProjects = new() { [11] = 10, [22] = 51 };

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ACardlessReportForAnotherProjectNeverTakesTheSlotsLease(string engine)
    {
        FleetWorkPreviewView[] previews =
        [
            Preview("codex-1", "docs", engine, 101, null) with
            {
                SummaryText = "p51 docs PR #101", TerminalTail = $"docs | project 51 | {engine} | PR #101 | fix/docs | no linked card"
            }
        ];
        var leases = new[] { Lease(11, "codex-1", "Codex") };
        // The owner of card 11 may be known only from the lease.
        foreach (var owners in new[] { new Dictionary<int, int>(), TwoProjects })
        {
            Assert.Empty(Rows(Build(previews, [Card(11)], leases: leases, machineProject: null, cardProjects: owners)));
            var row = Assert.Single(Rows(Build(previews, [], leases: leases, project: 51, machineProject: null, cardProjects: owners)));
            Assert.Equal(("docs", null, 101), (row.LaneName, row.TaskId, row.PullNumber!.Value));
            Assert.Equal(51, Assert.Single(FleetLaneReportSet.Place(previews, leases, owners, new Dictionary<string, int>(), Now)).ProjectId);
        }
    }

    [Fact]
    public void ACardlessReportKeepsItsOwnEngineWhenTheLeaseNamesAnother()
    {
        var other = Assert.Single(Rows(Build([Preview("codex-1", "a", "claude", 7, null)], [Card(11)], leases: [Lease(11, "codex-1", "Codex")])));
        Assert.Equal(("Claude", null), (other.Engine, other.TaskId));
        foreach (var provider in new[] { "Claude", "GSD" })
        {
            var same = Assert.Single(Rows(Build([Preview("codex-1", "a", "claude", 7, null)], [Card(11)], leases: [Lease(11, "codex-1", provider)])));
            // The older lease may tell the engine, but not a card that the lane says it does not have.
            Assert.Equal(("Claude", null), (same.Engine, same.TaskId));
        }
    }

    [Fact]
    public void APlainPreviewWithAStaleStoredCardFollowsTheSlotsCurrentWork()
    {
        var plain = Plain("codex-1", 11, "PROJECT-51-OUTPUT");
        int Count(int project, FleetWorkPreviewView preview, FleetTaskLeaseView[] leases, TeamMachine? machine = null) =>
            FleetLaneReportSet.PreviewsFor(project, [preview], leases, TwoProjects, new Dictionary<string, int>(), Now,
                machine is null ? null : [machine]).Count;

        FleetTaskLeaseView[] lease = [Lease(22, "codex-1", "Codex", project: 51)];
        Assert.Equal((0, 1), (Count(10, plain, lease), Count(51, plain, lease)));
        var beat = Machine() with { CurrentCardId = 22, WorktreeBranch = "codex-1" };
        Assert.Equal((0, 1), (Count(10, plain, [], beat), Count(51, plain, [], beat)));
        // Text that names the stored card confirms it, and so does the lack of any other claim on the slot.
        Assert.Equal((1, 0), (Count(10, plain with { SummaryText = "card #11" }, lease), Count(51, plain with { SummaryText = "card #11" }, lease)));
        Assert.Equal((1, 0), (Count(10, plain, []), Count(51, plain, [])));
    }

    [Fact]
    public async Task TheStoreDropsAPreviousCardOnceAnotherCardHoldsTheSlot()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = new Project { Id = 10, Name = "Ten" }, Tasks = [new TaskItem { Id = 11, Name = "Eleven" }] });
            db.Add(new Feature { Name = "B", Project = new Project { Id = 51, Name = "GSD" }, Tasks = [new TaskItem { Id = 22, Name = "TwentyTwo" }] });
            await db.SaveChangesAsync();
        }
        var store = new FleetWorkPreviewStore(factory, TimeProvider.System);
        FleetWorkPreviewWrite Write(int? card) => new("pc:T00FJLE", "codex-1", card, "terminal", null, "output", null, null, null, null);
        await store.UpsertAsync(Write(11));
        Assert.Equal(11, (await store.UpsertAsync(Write(null))).TaskId);

        await new FleetLeaseStore(factory, TimeProvider.System, new FleetAssignmentStore(factory))
            .AcquireAsync(22, new FleetLeaseWrite("pc:T00FJLE", "codex-1", "Codex", 600));
        Assert.Null((await store.UpsertAsync(Write(null))).TaskId);
    }

    [Fact]
    public void InventoryLanesOfAnotherProjectStayOffTheBoard()
    {
        var machine = Machine() with { CodexRuns = 1, Lanes = [new("codex-1", "working", "PR #33")] };
        // The PC serves only project 51.
        AssertNoWork(Build([], [Card(5)], machine, machineProject: 51), exceptCard: 5);
        Assert.Equal(33, Assert.Single(Rows(Build([], [], machine, project: 51, machineProject: 51))).PullNumber);

        // The PC serves both, and the lane's preview names a card of project 10.
        var plain = Plain("codex-1", 11, "output");
        AssertNoWork(Build([plain], [], machine, project: 51, machineProject: null, cardProjects: TwoProjects));
        Assert.Equal(11, Assert.Single(Rows(Build([plain], [Card(11)], machine, machineProject: null, cardProjects: TwoProjects))).TaskId);

        // The PC serves two projects, and neither is this one.
        var enabled = FleetLaneReportSet.ProjectsByMachine([("pc:T00FJLE", 51), ("pc:T00FJLE", 52)]);
        AssertNoWork(FleetBoardComposer.Build(Input([], [], machine, project: 10, machineProject: null) with { EnabledProjects = enabled }));
        // It serves both of these, and nothing says which one the lane works for.
        foreach (var served in new[] { 51, 52 })
            AssertNoWork(FleetBoardComposer.Build(Input([], [], machine, project: served, machineProject: null) with { EnabledProjects = enabled }));
    }

    [Fact]
    public void WorkOnThisProjectsCardShowsEvenOnAPcAssignedElsewhere()
    {
        var machine = Machine() with { CodexRuns = 2, Lanes = [new("codex-1", "working"), new("codex-2", "working")] };
        var model = Build([], [Card(11)], machine, [Lease(11, "codex-1", "Codex")], machineProject: 51);
        Assert.Equal(11, Assert.Single(Rows(model)).TaskId);
        Assert.Equal(1, model.RunningLanes());
    }

    [Fact]
    public void SameNamedLanesOfTwoProjectsBothStay()
    {
        FleetWorkPreviewView[] previews =
            [Preview("codex-1", "review", "codex", 7, 11, Now.AddMinutes(-1)), Preview("codex-2", "review", "codex", 8, 22)];
        foreach (var leases in new FleetTaskLeaseView[][] { [], [Lease(22, "review", "Codex", 0, 51)] })
        {
            var ten = Build(previews, [Card(11)], leases: leases, machineProject: null, cardProjects: TwoProjects);
            Assert.Equal(("codex-1", 11), (Assert.Single(Rows(ten)).SlotId, Rows(ten)[0].TaskId!.Value));
            Assert.Equal(1, ten.RunningLanes());
            var gsd = Build(previews, [Card(22)], leases: leases, project: 51, machineProject: null, cardProjects: TwoProjects);
            Assert.Equal(22, Assert.Single(Rows(gsd)).TaskId);
            Assert.Equal(1, gsd.RunningLanes());
        }
    }

    [Fact]
    public void AMoveFromAnUntaggedToATaggedReportIsOneLane()
    {
        var model = Build(
            [
                Preview("codex-1", "review", "codex", 7, 22, Now.AddMinutes(-1)),
                Preview("codex-2", "review", "codex", 7, 22) with
                {
                    SummaryText = "p51 review PR #7", TerminalTail = "review | project 51 | codex | PR #7 | fix/r | card #22"
                }
            ], [Card(22)], Machine() with { CurrentCardId = 22, WorktreeBranch = "codex-1" },
            project: 51, machineProject: null, cardProjects: TwoProjects);
        var row = Assert.Single(Rows(model));
        Assert.Equal(("codex-2", false), (row.SlotId, row.SharedCard));
        Assert.Single(model.LiveStrip);
        Assert.Equal(1, model.RunningLanes());
    }

    [Fact]
    public void AHeartbeatFromAnotherSlotOnTheSameCardIsASecondWorker()
    {
        var machine = Machine() with { CurrentCardId = 11, WorktreeBranch = "codex-2" };
        foreach (var pc in new[] { machine, machine with { CodexRuns = 2, Lanes = [new("codex-1", "working"), new("codex-2", "working")] } })
        {
            var model = Build([Preview("codex-1", "alpha", "codex", 7, 11)], [Card(11)], pc);
            Assert.Equal([("alpha", 11, true), ("codex-2", 11, true)], Rows(model).Select(r => (r.LaneName, r.TaskId!.Value, r.SharedCard)));
            Assert.Equal(2, model.RunningLanes());
            Assert.Equal(["codex-1", "codex-2"], Assert.Single(Tiles(model)).Chips!.Select(c => c.Label).Order());
        }

        // The same slot, lane name or branch is the reporting lane itself.
        foreach (var name in new[] { "codex-1", "alpha", "fix/lane-alpha", "fix/other" })
            Assert.Equal(1, Build([Preview("codex-1", "alpha", "codex", 7, 11)], [Card(11)], machine with { WorktreeBranch = name }).RunningLanes());
    }

    [Fact]
    public void AClippedReportKeepsAnotherSlotsHeartbeat()
    {
        var clipped = Preview("codex-1", "alpha", "codex", 7, null) with { TerminalTail = "rest of the output" };
        var machine = Machine() with { CurrentCardId = 22, WorktreeBranch = "codex-2" };
        var model = Build([clipped], [Card(22)], machine);
        Assert.Equal([("alpha", null), ("codex-2", 22)], Rows(model).Select(r => (r.LaneName, r.TaskId)));
        Assert.Equal(2, model.RunningLanes());
        // This may be the clipped lane's own branch.
        Assert.Single(Rows(Build([clipped], [Card(22)], machine with { WorktreeBranch = "hotfix" })));
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(-11)]
    public void ReacquiringTheSameCardStartsANewRun(int reported)
    {
        FleetWorkPreviewView[] previews = [Preview("codex-1", "old", "codex", 7, 11, Now.AddMinutes(reported))];
        var row = Assert.Single(Rows(Build(previews, [Card(11)], leases: [Lease(11, "codex-1", "Codex", -1)])));
        Assert.Equal(("codex-1", null, FleetLaneLight.Running), (row.LaneName, row.PullNumber, row.Light));

        var plain = Plain("codex-1", 11, "output") with { SummaryText = "PR #7", CapturedAt = Now.AddMinutes(reported) };
        Assert.Null(Assert.Single(Rows(Build([plain], [Card(11)], leases: [Lease(11, "codex-1", "Codex", -1)]))).PullNumber);

        // A renewed lease keeps its acquisition time, so this is still the run that reported.
        var renewed = Assert.Single(Rows(Build(previews, [Card(11)], leases: [Lease(11, "codex-1", "Codex", -20)])));
        Assert.Equal(7, renewed.PullNumber);
    }

    [Theory]
    [InlineData("PR #7 · fix/old")]
    [InlineData("old PR #7")]
    public void CurrentInventoryBeatsAnOldPreview(string summary)
    {
        var old = Plain("codex-1", null, "output") with { SummaryText = summary, CapturedAt = Now.AddMinutes(-11) };
        var model = Build([old], [], Machine() with { Lanes = [new("codex-1", "working", "PR #33")] });
        var row = Assert.Single(Rows(model));
        Assert.Equal((33, null), (row.PullNumber!.Value, row.Branch));
        Assert.Equal("PR #33", Assert.Single(Tiles(model)).PullRequest!.Label);
    }

    [Fact]
    public void AHeartbeatNamingAnIdleLaneGivesNothingToTheRunningOne()
    {
        var model = Build([], [Card(99)], Machine() with
        {
            WorktreeBranch = "beta", EngineStatus = "PR #99 card #99", Lanes = [new("alpha", "working"), new("beta", "idle")]
        });
        var row = Assert.Single(Rows(model), r => r.LaneName == "alpha");
        Assert.Equal((null, null), (row.PullNumber, row.TaskId));
        Assert.DoesNotContain("99", Assert.Single(model.LiveStrip, b => b.LaneId == "alpha").Preview.FallbackText);
    }

    [Fact]
    public void ARenewedLeaseKeepsALateReporterRunningAndShared()
    {
        var model = Build(
            [Preview("codex-1", "a", "codex", 7, 11, Now.AddMinutes(-5)), Preview("codex-2", "b", "codex", 8, 11)],
            [Card(11)], leases: [Lease(11, "codex-1", "Codex", -6)]);
        Assert.Equal([true, true], Rows(model).Select(r => r.SharedCard));
        Assert.All(Rows(model), r => Assert.Equal(FleetLaneLight.Running, r.Light));
        Assert.Equal(2, model.RunningLanes());
    }

    [Theory]
    [InlineData("real | shell | PR #0 | x | card #11")]
    [InlineData("real | shell | PR #99999999999 | x | card #11")]
    [InlineData("real | shell | PR #5 | x | card #0")]
    [InlineData("real | project 0 | shell | PR #5 | x | card #11")]
    public void AHeaderWithAnImpossibleNumberDoesNotOverrideTheSummary(string firstLine)
    {
        var report = FleetLaneReportSet.Parse(Preview("codex-1", "real", "codex", 42, null) with { TerminalTail = firstLine });
        Assert.Equal(("real", null, 42, null), (report!.LaneName, report.Engine, report.PullNumber, report.TaskId));
    }

    // Third review. Projects 10 and 51 share the PC unless a test says otherwise. Card 11 is project 10's, card 22 is 51's.

    private static FleetBoardModel Shared(
        int project, TeamMachine machine, FleetWorkPreviewView[] previews, FleetTaskLeaseView[]? leases = null,
        FleetSlotAssignment[]? assigned = null, TaskItem? card = null) =>
        FleetBoardComposer.Build(Input(previews, [card ?? Card(project == 10 ? 11 : 22)], machine, leases,
            project: project, machineProject: null, cardProjects: TwoProjects) with { SlotAssignments = assigned ?? [] });

    private static string AllText(FleetBoardModel model) => string.Join("\n",
        model.LiveStrip.Select(b => b.Preview.FallbackText).Concat(Tiles(model).SelectMany(t =>
            new[] { t.Title, t.Preview.FallbackText, t.PullRequest?.Label }.Concat((t.Previews ?? []).Select(p => p.FallbackText)))));

    [Theory]
    [InlineData(11, null, 0)] // the stored card survived from the slot's previous run
    [InlineData(null, 11, -1)] // a heartbeat on the other project's card, older than the preview
    [InlineData(null, 11, 0)]
    public void APlainPreviewThatNamesACardShowsOnlyOnThatCardsProject(int? stored, int? beat, int beatMinutes)
    {
        var machine = Machine() with
        {
            Lanes = [new("codex-1", "working")], CurrentCardId = beat, WorktreeBranch = beat is null ? null : "codex-1",
            SampleAt = new DateTimeOffset(Now.AddMinutes(beatMinutes))
        };
        FleetWorkPreviewView[] previews = [Plain("codex-1", stored, "card #22 marker") with { CapturedAt = beatMinutes == 0 && beat != null ? Now.AddMinutes(-1) : Now }];
        var ten = Shared(10, machine, previews);
        var gsd = Shared(51, machine, previews);
        Assert.DoesNotContain("marker", AllText(ten));
        Assert.Contains("marker", string.Concat(FleetLaneReportSet.Apply(Input(previews, [Card(22)], machine, project: 51,
            machineProject: null, cardProjects: TwoProjects)).Previews.Select(p => p.TerminalTail)));
        // One worker: on the board of the heartbeat card, or without one on the board of the named card.
        Assert.Equal(beat is null ? (0, 1) : (1, 0), (ten.RunningLanes(), gsd.RunningLanes()));
        if (beat is null) Assert.Contains("marker", AllText(gsd));
    }

    [Fact]
    public void AStoredCardConfirmedByTheSlotsLeaseOutranksACardMentionedInTheText()
    {
        FleetWorkPreviewView[] previews = [Plain("codex-1", 11, "follow-up to card #22")];
        FleetTaskLeaseView[] leases = [Lease(11, "codex-1", "Codex")];
        Assert.Contains("follow-up", AllText(Shared(10, Machine(), previews, leases)));
        AssertNoWork(Shared(51, Machine(), previews, leases), exceptCard: 22);
    }

    [Fact]
    public async Task TheStoreDropsAPreviousCardWhenTheNewTextNamesAnother()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = new Project { Id = 10, Name = "Ten" }, Tasks = [new TaskItem { Id = 11, Name = "Eleven" }] });
            db.Add(new Feature { Name = "B", Project = new Project { Id = 51, Name = "GSD" }, Tasks = [new TaskItem { Id = 22, Name = "TwentyTwo" }] });
            await db.SaveChangesAsync();
        }
        var store = new FleetWorkPreviewStore(factory, TimeProvider.System);
        async Task<int?> Write(int? card, string text) =>
            (await store.UpsertAsync(new("pc:T00FJLE", "codex-1", card, "terminal", null, text, null, null, null, null))).TaskId;
        Assert.Equal(11, await Write(11, "output"));
        Assert.Equal(11, await Write(null, "card #11 again"));
        Assert.Equal(11, await Write(null, "card #999 does not exist"));
        Assert.Null(await Write(null, "card #22 marker"));
        // A card sent on purpose is kept.
        Assert.Equal(11, await Write(11, "after card #22"));
    }

    [Theory]
    [InlineData("codex-1")]
    [InlineData(null)]
    [InlineData("fix/x")]
    public void AHeartbeatThatNamesItsCardOnlyInTextStaysOnThatCardsProject(string? branch)
    {
        var machine = Machine() with
        {
            Lanes = [new("codex-1", "working")], CodexRuns = 1, WorktreeBranch = branch, EngineStatus = "PR #777 card #22 private"
        };
        var ten = Shared(10, machine, []);
        AssertNoWork(ten, exceptCard: 11);
        Assert.DoesNotContain("777", AllText(ten));
        var gsd = Shared(51, machine, []);
        Assert.Equal(22, Assert.Single(gsd.LiveStrip).TaskId);
        Assert.Equal([22], Building(gsd));
    }

    [Fact]
    public void AnUnplacedHeartbeatIsNotGivenToTheOnlyLaneLeftOnTheBoard()
    {
        var machine = Machine() with { Lanes = [new("codex-1", "working"), new("codex-2", "working")], EngineStatus = "PR #777 private" };
        var ten = Shared(10, machine, [], [Lease(11, "codex-1", "Codex"), Lease(22, "codex-2", "Codex", project: 51)]);
        Assert.Equal(1, ten.RunningLanes());
        Assert.DoesNotContain("777", AllText(ten));
    }

    [Fact]
    public void TheNewestAssignmentTakesTheSlotFromAnotherProjectsOldPreview()
    {
        TaskItem Assigned(int id, int minutesAgo)
        {
            var card = Card(id);
            card.Assignee = "T00FJLE · Codex · codex-1";
            card.UpdatedAt = Now.AddMinutes(-minutesAgo);
            return card;
        }
        var (mine, theirs) = (Assigned(11, 0), Assigned(22, 120));
        FleetSlotAssignment[] all = [FleetSlotAssignment.From(mine, 10, Now)!, FleetSlotAssignment.From(theirs, 51, Now)!];
        FleetWorkPreviewView[] old = [Plain("codex-1", 22, "old output") with { CapturedAt = Now.AddHours(-2) }];
        foreach (var machine in new[]
                 {
                     Machine() with { Lanes = [new("codex-1", "working", "PR #17")] },
                     Machine() with { Lanes = [new("codex-1", "working", "PR #17")], CodexRuns = 1 }
                 })
        {
            var ten = Shared(10, machine, old, assigned: all, card: mine);
            Assert.Equal((11, 17), (Assert.Single(Rows(ten)).TaskId!.Value, Rows(ten)[0].PullNumber!.Value));
            Assert.Equal(1, ten.RunningLanes());
            Assert.Equal([11], Building(ten));
            AssertNoWork(Shared(51, machine, old, assigned: all, card: theirs), exceptCard: 22);
        }

        // A preview sent after the assignment is newer evidence.
        var fresh = Plain("codex-1", 22, "new output") with { CapturedAt = Now };
        mine.UpdatedAt = Now.AddMinutes(-5);
        all[0] = FleetSlotAssignment.From(mine, 10, Now)!;
        var pc = Machine() with { Lanes = [new("codex-1", "working")] };
        AssertNoWork(Shared(10, pc, [fresh], assigned: all, card: mine), exceptCard: 11);
        Assert.Equal(1, Shared(51, pc, [fresh], assigned: all, card: theirs).RunningLanes());
    }

    [Fact]
    public async Task TheBoardInputCarriesAssignmentsAndHeartbeatCardsOfEveryProject()
    {
        using var factory = new SqliteFileTestFactory();
        var project = new Project { Id = 10, Name = "Ten" };
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = project, Tasks = [new TaskItem { Id = 11, Name = "Eleven" }] });
            db.Add(new Feature
            {
                Name = "B", Project = new Project { Id = 51, Name = "GSD" },
                Tasks =
                [
                    new TaskItem { Id = 22, Name = "TwentyTwo", Status = WorkStatus.InProgress, Assignee = "T00FJLE · Codex · codex-1" },
                    new TaskItem { Id = 33, Name = "Finished", Status = WorkStatus.Done, Assignee = "T00FJLE · Codex · codex-2" }
                ]
            });
            await db.SaveChangesAsync();
        }
        var input = await new FleetWorkPreviewStore(factory, TimeProvider.System).BoardInputAsync(
            project, [], [Machine() with { EngineStatus = "card #11" }], [], [Plain("codex-3", 33, "card #22")], []);
        var assignment = Assert.Single(input.SlotAssignments);
        Assert.Equal((22, 51, "T00FJLE", "codex-1"), (assignment.TaskId, assignment.ProjectId, assignment.MachineName, assignment.LaneId));
        Assert.Equal([(11, 10), (22, 51), (33, 51)], input.CardProjects.Select(p => (p.Key, p.Value)).Order());
    }

    [Fact]
    public void OfTwoProjectsLeasesOnOneSlotOnlyTheNewestShowsItsOutput()
    {
        var machine = Machine() with { CodexRuns = 1, WorktreeBranch = "codex-1", EngineStatus = "PR #93 marker" };
        FleetTaskLeaseView[] leases = [Lease(11, "codex-1", "Codex", -5), Lease(22, "codex-1", "Codex", -1, 51)];
        var ten = Shared(10, machine, [], leases);
        AssertNoWork(ten, exceptCard: 11);
        Assert.DoesNotContain("marker", AllText(ten));
        var gsd = Shared(51, machine, [], leases);
        Assert.Equal((22, 93), (Assert.Single(Rows(gsd)).TaskId!.Value, Rows(gsd)[0].PullNumber!.Value));
        Assert.Equal(1, gsd.RunningLanes());
    }

    [Theory]
    [InlineData("reportB")]
    [InlineData("codex-2")]
    public void ALaneNamedLikeAnotherSlotNeverBorrowsThatSlotsLease(string holder)
    {
        FleetWorkPreviewView[] previews =
            [Preview("codex-1", "codex-2", "codex", 99, null), Preview("codex-2", holder, "codex", 88, 22, Now.AddMinutes(-1))];
        FleetTaskLeaseView[] leases = [Lease(22, "codex-2", "Codex", project: 51)];
        AssertNoWork(Shared(10, Machine(), previews, leases), exceptCard: 11);
        var gsd = Shared(51, Machine(), previews, leases);
        Assert.Equal(("codex-2", 88), (Assert.Single(Rows(gsd)).SlotId, Rows(gsd)[0].PullNumber!.Value));
        Assert.Equal(1, gsd.RunningLanes());
        var placed = FleetLaneReportSet.Place(previews, leases, TwoProjects, new Dictionary<string, int>(), Now);
        Assert.Equal([(88, 51), (99, null)], placed.Select(p => (p.Report.PullNumber!.Value, p.ProjectId)).Order());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public void AHeartbeatBesideALeaseOnTheSameCardIsASecondWorker(int? processes)
    {
        var machine = Machine() with { CurrentCardId = 11, WorktreeBranch = "codex-2", EngineStatus = "PR #902", CodexRuns = processes };
        var model = Build([], [Card(11)], machine, [Lease(11, "codex-1", "Codex")]);
        Assert.Equal([("codex-1", 11, true), ("codex-2", 11, true)], Rows(model).Select(r => (r.LaneName, r.TaskId!.Value, r.SharedCard)));
        Assert.Equal((2, 2), (model.RunningLanes(), model.LiveStrip.Count));
        Assert.Equal(["codex-1", "codex-2"], Assert.Single(Tiles(model)).Chips!.Select(c => c.Label).Order());

        // The leased lane's own slot or branch is not a second worker.
        foreach (var name in new[] { "codex-1", "fix/x", "hotfix" })
            Assert.Equal(1, Build([], [Card(11)], machine with { WorktreeBranch = name, CodexRuns = 1 }, [Lease(11, "codex-1", "Codex")]).RunningLanes());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACardNamedInPreviewTextOutranksThePcsOnlyProject(bool inventory)
    {
        var machine = Machine() with { CodexRuns = 1, Lanes = inventory ? [new("codex-1", "working")] : [] };
        FleetWorkPreviewView[] previews = [Plain("codex-1", null, "card #22 output")];
        FleetBoardModel Board(int project) => FleetBoardComposer.Build(Input(previews, [Card(project == 10 ? 11 : 22)], machine,
            project: project, machineProject: 10, cardProjects: TwoProjects) with
            { EnabledProjects = FleetLaneReportSet.ProjectsByMachine([("pc:T00FJLE", 10)]) });
        AssertNoWork(Board(10), exceptCard: 11);
        var gsd = Board(51);
        Assert.Equal((22, 1), (Assert.Single(gsd.LiveStrip).TaskId!.Value, gsd.RunningLanes()));
        Assert.Equal([22], Building(gsd));
    }

    [Fact]
    public void AProcessCountDoesNotRedrawAWorkerPlacedOnAnotherProject()
    {
        FleetWorkPreviewView[] previews = [Plain("codex-1", 22, "output")];
        AssertNoWork(Shared(10, Machine() with { CodexRuns = 1 }, previews), exceptCard: 11);
        Assert.Equal(22, Assert.Single(Shared(51, Machine() with { CodexRuns = 1 }, previews).LiveStrip).TaskId);
        // A second process shows only when the PC serves this project alone, under an id that is not the other project's lane.
        var second = Plain("codex-2", 22, "output");
        AssertNoWork(Shared(10, Machine() with { CodexRuns = 2 }, [second]), exceptCard: 11);
        Assert.Equal("codex-1", Assert.Single(Build([second], [Card(11)], Machine() with { CodexRuns = 2 },
            cardProjects: TwoProjects).LiveStrip).LaneId);
    }

    [Theory]
    [InlineData(-5, 912)]
    [InlineData(0, 123)]
    public void ALateReportTakesThePullRequestOfItsCurrentInventoryLane(int reported, int expected)
    {
        FleetWorkPreviewView[] previews = [Preview("codex-1", "alpha", "codex", 123, 11, Now.AddMinutes(reported))];
        foreach (var name in new[] { "codex-1", "alpha" })
        {
            var row = Assert.Single(Rows(Build(previews, [Card(11)], Machine() with { Lanes = [new(name, "working", "PR #912")] })));
            Assert.Equal((expected, FleetLaneLight.Running), (row.PullNumber!.Value, row.Light));
            Assert.Equal(expected == 123 ? "fix/lane-alpha" : null, row.Branch);
        }
        // An idle lane, or a sample older than the report, says nothing newer.
        foreach (var machine in new[]
                 {
                     Machine() with { Lanes = [new("codex-1", "idle", "PR #912")] },
                     Machine() with { Lanes = [new("codex-1", "working", "PR #912")], SampleAt = new DateTimeOffset(Now.AddMinutes(-9)) }
                 })
            Assert.Equal(123, Assert.Single(Rows(Build(previews, [Card(11)], machine))).PullNumber);
    }

    [Fact]
    public void ThePullRequestAddressComesFromTheCurrentCardAndNotFromAnOldPreview()
    {
        FleetWorkPreviewView[] previews = [Plain("codex-2", null, "https://github.com/old/repo/pull/77") with { CapturedAt = Now.AddMinutes(-5) }];
        var machine = Machine() with { CurrentCardId = 11, WorktreeBranch = "codex-2", Lanes = [new("codex-2", "working", "PR #77")] };
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>> { [11] = [new("https://github.com/new/repo/pull/77", "PR #77", "open", null)] };
        var linked = Build(previews, [Card(11)], machine, links: links);
        Assert.Equal("https://github.com/new/repo/pull/77", Assert.Single(Rows(linked)).PullUrl);
        Assert.Equal("https://github.com/new/repo/pull/77", Assert.Single(Tiles(linked)).PullRequest!.Url);
        // The inventory gives the number, and an older preview with the same number does not say which repository.
        var row = Assert.Single(Rows(Build(previews, [Card(11)], machine)));
        Assert.Equal((77, null), (row.PullNumber!.Value, row.PullUrl));
    }

    [Fact]
    public void AReportFromTheFutureDoesNotReplaceTheCurrentOne()
    {
        FleetWorkPreviewView[] previews =
            [Preview("codex-1", "alpha", "codex", 77, 11, Now.AddMinutes(-1)), Preview("codex-2", "alpha", "codex", 88, 11, Now.AddDays(1))];
        var model = Build(previews, [Card(11)], leases: [Lease(11, "codex-1", "Codex")]);
        Assert.Equal(("codex-1", 77), (Assert.Single(Rows(model)).SlotId, Rows(model)[0].PullNumber!.Value));
        Assert.Equal((1, 1), (model.RunningLanes(), model.LiveStrip.Count));
        Assert.Empty(Rows(Build([previews[1]], [Card(11)])));
    }

    [Theory]
    [InlineData("real | shell | PR # | x | card #11")]
    [InlineData("real | project 10 | shell | PR # | x | card #11")]
    public void AHeaderWithAnEmptyPullRequestDoesNotOverrideTheSummary(string firstLine)
    {
        var report = FleetLaneReportSet.Parse(Preview("codex-1", "real", "codex", 42, null) with { TerminalTail = firstLine });
        Assert.Equal(("real", null, 42, null), (report!.LaneName, report.Engine, report.PullNumber, report.TaskId));
    }

    [Theory]
    [InlineData("https://github.com/ex/repo/pull/123", "https://github.com/ex/repo/pull/123")]
    [InlineData("see (https://github.com/ex/repo/pull/123/files) and https://github.com/ex/repo/pull/123.", "https://github.com/ex/repo/pull/123")]
    [InlineData("https://github.com/ex/repo/pull/123 https://github.com/other/repo/pull/123", null)]
    [InlineData("https://github.com/ex/repo/pull/1234", null)]
    [InlineData("http://github.com/ex/repo/pull/123", null)]
    public void ACardlessReportLinksThePullRequestItsOwnOutputNames(string output, string? expected)
    {
        var preview = Preview("codex-1", "alpha", "codex", 123, null);
        var model = Build([preview with { TerminalTail = preview.TerminalTail + "\n" + output }], []);
        Assert.Equal(expected, Assert.Single(Rows(model)).PullUrl);
        Assert.Equal(expected ?? "", Assert.Single(Tiles(model)).PullRequest!.Url);
    }

    // Fourth review.

    private static FleetBoardModel OnPcOf(
        int pcProject, int project, TeamMachine machine, FleetWorkPreviewView[] previews,
        FleetTaskLeaseView[]? leases = null, FleetSlotAssignment[]? assigned = null, TaskItem? card = null) =>
        FleetBoardComposer.Build(Input(previews, [card ?? Card(project == 10 ? 11 : 22)], machine, leases,
            project: project, machineProject: pcProject, cardProjects: TwoProjects) with
        {
            SlotAssignments = assigned ?? [],
            EnabledProjects = FleetLaneReportSet.ProjectsByMachine([("pc:T00FJLE", pcProject)])
        });

    [Theory]
    [InlineData(-15)]
    [InlineData(-1)]
    public void ANewHeartbeatDoesNotTakeThePreviousProjectsOutput(int captured)
    {
        FleetWorkPreviewView[] previews =
            [Plain("codex-1", 11, "alpha-prior-output PR #978") with { CapturedAt = Now.AddMinutes(captured) }];
        var machine = Machine() with { CodexRuns = 1, CurrentCardId = 22, WorktreeBranch = "codex-1", Lanes = [new("codex-1", "working")] };
        var gsd = Shared(51, machine, previews);
        Assert.Equal((22, 1), (Assert.Single(gsd.LiveStrip).TaskId!.Value, gsd.RunningLanes()));
        Assert.DoesNotContain("alpha", AllText(gsd));
        Assert.Null(Assert.Single(Rows(gsd)).PullNumber);
        AssertNoWork(Shared(10, machine, previews), exceptCard: 11);
    }

    [Fact]
    public async Task TheStoreDropsAPreviousCardOnceAHeartbeatGivesTheSlotAnother()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature
            {
                Name = "A", Project = new Project { Id = 10, Name = "Ten" },
                Tasks = [new TaskItem { Id = 11, Name = "Eleven" }, new TaskItem { Id = 22, Name = "TwentyTwo" }]
            });
            await db.SaveChangesAsync();
        }
        var store = new FleetWorkPreviewStore(factory, TimeProvider.System);
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        async Task<int?> Write(int? card) =>
            (await store.UpsertAsync(new("pc:T00FJLE", "codex-1", card, "terminal", null, "output", null, null, null, null))).TaskId;
        Task Beat(string lane, int card) => beats.RecordAsync(new("t00fjle", null, null, null, 0, 1, lane, card, "test", false, null, null), default);
        await Write(11);
        await Beat("codex-1", 11);
        Assert.Equal(11, await Write(null));
        await Beat("codex-2", 22);
        Assert.Equal(11, await Write(null));
        await Beat("codex-1", 22);
        Assert.Null(await Write(null));
        // A card sent on purpose is kept.
        Assert.Equal(11, await Write(11));
    }

    [Theory]
    [InlineData(22, "codex-1", 0)]
    [InlineData(22, "codex-1", -5)]
    [InlineData(null, "codex-1", 0)]
    [InlineData(null, "runner", 0)]
    [InlineData(22, null, 0)]
    public void AClippedReportStaysWithItsStoredCardOrHeartbeat(int? stored, string? beatLane, int captured)
    {
        // The PC is enabled only for project 10, and both pieces of evidence name a card of project 51.
        FleetWorkPreviewView[] previews =
        [
            Preview("codex-1", "runner", "codex", 901, null, Now.AddMinutes(captured)) with { TaskId = stored, TerminalTail = "clipped-output" }
        ];
        var machine = Machine() with { CodexRuns = 1, CurrentCardId = beatLane is null ? null : 22, WorktreeBranch = beatLane };
        var ten = OnPcOf(10, 10, machine, previews);
        AssertNoWork(ten, exceptCard: 11);
        Assert.DoesNotContain("clipped", AllText(ten));
        var gsd = OnPcOf(10, 51, machine, previews);
        var row = Assert.Single(Rows(gsd));
        // Only a heartbeat confirms the card. A stored one can be left over, so it gives just the project.
        Assert.Equal((901, beatLane is null ? null : 22), (row.PullNumber!.Value, row.TaskId));
        if (captured == 0)
        {
            Assert.Equal(1, gsd.RunningLanes());
            Assert.Contains("clipped", AllText(gsd));
        }
        var placed = FleetLaneReportSet.Place(previews, [], TwoProjects, new Dictionary<string, int> { ["T00FJLE"] = 10 }, Now, [machine]);
        Assert.Equal(51, Assert.Single(placed).ProjectId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACardlessPreviewStaysWithTheSlotsCurrentAssignment(bool pcOfTheOlderProject)
    {
        TaskItem Assigned(int id, int minutesAgo)
        {
            var card = Card(id);
            card.Assignee = "T00FJLE · Codex · codex-1";
            card.ClaimedAt = card.UpdatedAt = Now.AddMinutes(-minutesAgo);
            return card;
        }
        var (older, newer) = (Assigned(11, 120), Assigned(22, 1));
        FleetSlotAssignment[] all = [FleetSlotAssignment.From(older, 10, Now)!, FleetSlotAssignment.From(newer, 51, Now)!];
        var machine = Machine() with { Lanes = [new("codex-1", "working", "PR #98")] };
        FleetBoardModel Board(int project, int captured)
        {
            FleetWorkPreviewView[] previews = [Plain("codex-1", null, "fresh marker") with { CapturedAt = Now.AddMinutes(captured) }];
            var card = project == 10 ? older : newer;
            return pcOfTheOlderProject ? OnPcOf(10, project, machine, previews, assigned: all, card: card)
                : Shared(project, machine, previews, assigned: all, card: card);
        }

        var gsd = Board(51, 0);
        Assert.Equal((22, 98, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, Rows(gsd)[0].PullNumber!.Value, gsd.RunningLanes()));
        Assert.Equal([22], Building(gsd));
        Assert.Contains("marker", AllText(gsd));
        var ten = Board(10, 0);
        AssertNoWork(ten, exceptCard: 11);
        Assert.DoesNotContain("marker", AllText(ten));

        // Taken before the new assignment, the preview still belongs to the older one, but the worker does not.
        Assert.Equal(1, Board(51, -2).RunningLanes());
        Assert.DoesNotContain("marker", AllText(Board(51, -2)));
        Assert.Empty(Board(10, -2).LiveStrip);
    }

    [Fact]
    public void ACardClaimedAfterTheHeartbeatTakesTheSlot()
    {
        var next = Card(22);
        next.Assignee = "T00FJLE · Codex · codex-1";
        next.ClaimedAt = Now.AddSeconds(-10);
        FleetSlotAssignment[] all = [FleetSlotAssignment.From(next, 51, Now)!];
        var machine = Machine() with
        {
            CurrentCardId = 11, WorktreeBranch = "codex-1", EngineStatus = "PR #99 marker", Lanes = [new("codex-1", "working")],
            SampleAt = new DateTimeOffset(Now.AddSeconds(-20))
        };
        AssertNoWork(Shared(10, machine, [], assigned: all), exceptCard: 11);
        var gsd = Shared(51, machine, [], assigned: all, card: next);
        Assert.Equal((22, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, gsd.RunningLanes()));
        Assert.DoesNotContain("marker", AllText(gsd));
        // A heartbeat sent after the claim is newer evidence.
        var later = machine with { SampleAt = new DateTimeOffset(Now) };
        Assert.Equal(1, Shared(10, later, [], assigned: all).RunningLanes());
        Assert.Equal(0, Shared(51, later, [], assigned: all, card: next).RunningLanes());
    }

    [Fact]
    public void AReportWithoutACardStaysWithTheProjectAssignedToItsSlot()
    {
        var card = Card(22);
        card.Assignee = "T00FJLE · Codex · codex-1";
        card.ClaimedAt = Now.AddMinutes(-1);
        FleetSlotAssignment[] all = [FleetSlotAssignment.From(card, 51, Now)!];
        FleetWorkPreviewView[] previews = [Preview("codex-1", "alpha", "codex", 7, null)];
        AssertNoWork(OnPcOf(10, 10, Machine(), previews, assigned: all), exceptCard: 11);
        foreach (var gsd in new[] { OnPcOf(10, 51, Machine(), previews, assigned: all, card: card), Shared(51, Machine(), previews, assigned: all, card: card) })
            Assert.Equal((7, null), (Assert.Single(Rows(gsd)).PullNumber!.Value, Rows(gsd)[0].TaskId));
    }

    [Theory]
    [InlineData(-20, -10)] // the lease started after the heartbeat
    [InlineData(0, -60)]
    public void ALeaseAndAHeartbeatForOneSlotAreOneWorker(int beatSeconds, int leaseSeconds)
    {
        var machine = Machine() with
        {
            CodexRuns = 1, CurrentCardId = 11, WorktreeBranch = "codex-1", EngineStatus = "PR #93 marker",
            SampleAt = new DateTimeOffset(Now.AddSeconds(beatSeconds))
        };
        FleetTaskLeaseView[] leases = [Lease(22, "codex-1", "Codex", project: 51) with { AcquiredAt = Now.AddSeconds(leaseSeconds) }];
        FleetWorkPreviewView[] previews = [Plain("codex-1", 11, "marker") with { CapturedAt = Now.AddSeconds(leaseSeconds - 20) }];
        AssertNoWork(Shared(10, machine, previews, leases), exceptCard: 11);
        var gsd = Shared(51, machine, previews, leases);
        Assert.Equal((22, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, gsd.RunningLanes()));
        Assert.DoesNotContain("marker", AllText(gsd));
    }

    [Fact]
    public void AnInventoryNameSharedByTwoSlotsGivesItsPullRequestToOneProjectOrNone()
    {
        FleetWorkPreviewView[] previews =
        [
            Preview("codex-1", "runner", "codex", 111, 11, Now.AddMinutes(-5)),
            Preview("codex-2", "runner", "codex", 222, 22, Now.AddMinutes(-5))
        ];
        var machine = Machine() with { Lanes = [new("runner", "working", "PR #902")] };
        foreach (var name in new[] { "runner", "codex-2" })
        {
            var known = machine with { CurrentCardId = 22, WorktreeBranch = name };
            var gsd = Shared(51, known, previews);
            Assert.Equal((902, FleetLaneLight.Running), (Assert.Single(Rows(gsd)).PullNumber!.Value, Rows(gsd)[0].Light));
            Assert.Equal(1, gsd.RunningLanes());
            var ten = Shared(10, known, previews);
            Assert.Equal((111, FleetLaneLight.Late), (Assert.Single(Rows(ten)).PullNumber!.Value, Rows(ten)[0].Light));
            Assert.Equal(0, ten.RunningLanes());
        }
        // Without the heartbeat nothing says which of the two is meant.
        foreach (var project in new[] { 10, 51 })
        {
            var model = Shared(project, machine, previews);
            Assert.Equal((project == 10 ? 111 : 222, FleetLaneLight.Late), (Assert.Single(Rows(model)).PullNumber!.Value, Rows(model)[0].Light));
            Assert.Equal(0, model.RunningLanes());
        }
    }

    [Theory]
    [InlineData(true, "codex-1")]
    [InlineData(true, null)]
    [InlineData(false, "codex-1")]
    [InlineData(false, null)]
    public void ALaneWithoutAKnownOwnerIsOnNoBoard(bool inventory, string? branch)
    {
        var machine = Machine() with
        {
            CodexRuns = 1, WorktreeBranch = branch, EngineStatus = "terminal with PR #897",
            Lanes = inventory ? [new("codex-1", "working", "PR #897"), new("codex-2", "idle", "PR #896")] : []
        };
        foreach (var project in new[] { 10, 51 })
        {
            var model = Shared(project, machine, [Plain("codex-1", null, "private PR #897")]);
            AssertNoWork(model, exceptCard: project == 10 ? 11 : 22);
            Assert.DoesNotContain("PR #89", AllText(model));
            Assert.Equal(0, Assert.Single(model.LanePcs).UnmatchedProcesses);
            // The idle lane keeps its place in the org chart, without its reference.
            Assert.Equal(inventory ? ["codex-2"] : [], Assert.Single(model.Org.Computers).Bots.Select(b => b.LaneId));
        }
        // A PC that serves one project is evidence enough.
        Assert.Equal(1, OnPcOf(10, 10, machine, []).RunningLanes());
        AssertNoWork(OnPcOf(10, 51, machine, []), exceptCard: 22);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(10, 0)]
    [InlineData(51, 0)]
    [InlineData(null, 1)]
    public void AHeartbeatWithItsCardOnlyInTextKeepsItsLaneAndCount(int? pcProject, int leases)
    {
        var machine = Machine() with
        {
            CodexRuns = 1 + leases, WorktreeBranch = leases == 0 ? "customslot" : "codex-2", EngineStatus = "card #22 PR #939"
        };
        FleetTaskLeaseView[] held = leases == 0 ? [] : [Lease(22, "codex-1", "Codex", project: 51)];
        FleetBoardModel Board(int project, TeamMachine pc) =>
            pcProject is int only ? OnPcOf(only, project, pc, [], held) : Shared(project, pc, [], held);
        foreach (var pc in new[] { machine, machine with { CurrentCardId = 22 } })
        {
            AssertNoWork(Board(10, pc), exceptCard: 11);
            var gsd = Board(51, pc);
            Assert.Equal(1 + leases, gsd.RunningLanes());
            var row = Assert.Single(Rows(gsd), r => r.LaneName == machine.WorktreeBranch);
            Assert.Equal((22, 939), (row.TaskId!.Value, row.PullNumber!.Value));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(11)]
    public void TheSameNumberInAnotherRepositoryIsAnotherPullRequest(int? card)
    {
        const string current = "https://github.com/current/repo/pull/77";
        var machine = Machine() with { Lanes = [new("codex-1", "working", current)] };
        var report = Preview("codex-1", "alpha", "codex", 77, card, Now.AddMinutes(-5));
        var model = Build([report with { TerminalTail = report.TerminalTail + "\nhttps://github.com/previous/repo/pull/77" }], [Card(11)], machine);
        var row = Assert.Single(Rows(model));
        Assert.Equal((77, current, null), (row.PullNumber!.Value, row.PullUrl, row.Branch));
        if (card is null)
        {
            var tile = Assert.Single(Tiles(model), t => t.TaskId is null);
            Assert.Equal((current, "PR #77"), (tile.PullRequest!.Url, tile.Title));
        }
        // Without an address of its own the report can be about the same pull request, so its branch stays.
        var plain = Assert.Single(Rows(Build([report], [Card(11)], machine)));
        Assert.Equal((current, "fix/lane-alpha"), (plain.PullUrl, plain.Branch));

        // The same holds for a sender without the header line.
        var old = Plain("codex-1", card, "https://github.com/previous/repo/pull/77\nbranch old/fix") with { CapturedAt = Now.AddMinutes(-5) };
        var older = Assert.Single(Rows(Build([old], [Card(11)], machine)));
        Assert.Equal((current, null), (older.PullUrl, older.Branch == "old/fix" ? older.Branch : null));
    }

    [Fact]
    public void APreviewFromTheFutureNeverReplacesCurrentInventory()
    {
        var machine = Machine() with { Lanes = [new("codex-1", "working", "PR #911")] };
        foreach (var future in new[]
                 {
                     Preview("codex-1", "future", "codex", 621, 11, Now.AddDays(1)),
                     Plain("codex-1", 11, "future PR #621") with { CapturedAt = Now.AddDays(1) }
                 })
        {
            var model = Build([future], [Card(11)], machine);
            Assert.Equal((911, null), (Assert.Single(Rows(model)).PullNumber!.Value, Rows(model)[0].TaskId));
            Assert.Equal(1, model.RunningLanes());
            Assert.DoesNotContain("621", AllText(model));
            Assert.DoesNotContain("future", AllText(model));
        }
    }

    [Theory]
    [InlineData("codex-1", 0, false)]
    [InlineData("codex-9", 0, false)]
    [InlineData("codex-9", -5, false)]
    [InlineData("codex-1", null, true)]
    public void AWorkerOfAnotherProjectIsNotAnUnmatchedProcessHere(string slot, int? reported, bool leased)
    {
        FleetWorkPreviewView[] previews = reported is int minutes ? [Preview(slot, "theirs", "codex", 5, 22, Now.AddMinutes(minutes))] : [];
        FleetTaskLeaseView[] leases = leased ? [Lease(22, slot, "Codex", project: 51)] : [];
        var machine = Machine() with { CodexRuns = 1, CurrentCardId = 22, WorktreeBranch = slot };
        foreach (var ten in new[] { Shared(10, machine, previews, leases), OnPcOf(10, 10, machine, previews, leases) })
        {
            AssertNoWork(ten, exceptCard: 11);
            Assert.Equal((0, 0), (Assert.Single(ten.LanePcs).UnmatchedProcesses, Assert.Single(ten.Org.Computers).Slots));
        }
        // A second process on this project's own PC is still reported.
        Assert.Equal(1, Assert.Single(OnPcOf(10, 10, machine with { CodexRuns = 2, WorktreeBranch = "codex-9" }, [Preview("codex-9", "theirs", "codex", 5, 22)]).LanePcs).UnmatchedProcesses);
    }

    // Fifth review.

    private static DateTimeOffset At(int seconds) => new(Now.AddSeconds(seconds));

    private static FleetSlotAssignment Claim(int card, string slot, int seconds) =>
        new(card, TwoProjects[card], "T00FJLE", slot, Now.AddSeconds(seconds));

    private static TaskItem Claimed(int card, string slot, int seconds)
    {
        var task = Card(card);
        task.Assignee = "T00FJLE · Codex · " + slot;
        task.ClaimedAt = Now.AddSeconds(seconds);
        return task;
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("runner PR #967", true)]
    [InlineData(null, false)]
    [InlineData("runner PR #967", false)]
    public void APreviewCapturedAfterTheHeartbeatStaysWithItsOwnCard(string? summary, bool sent)
    {
        var machine = Machine() with
        {
            CodexRuns = 1, CurrentCardId = 22, WorktreeBranch = "codex-1", EngineStatus = "card #22", SampleAt = At(-20), Lanes = [new("codex-1", "working")]
        };
        // An unsent card also survives in the store only when no older heartbeat gave the slot another one.
        FleetWorkPreviewView[] previews = [Plain("codex-1", 11, "marker PR #967") with { SummaryText = summary, TaskIdSent = sent }];
        foreach (var pc in new[] { machine, machine with { CurrentCardId = null } })
        {
            AssertNoWork(Shared(51, pc, previews), exceptCard: 22);
            var ten = Shared(10, pc, previews);
            Assert.Equal((967, 1), (Assert.Single(Rows(ten)).PullNumber!.Value, ten.RunningLanes()));
            Assert.Contains("marker", AllText(ten));
            if (sent || summary is null) Assert.Equal(11, Rows(ten)[0].TaskId);
        }
        // The slot's name comes only from the heartbeat, and its worker still shows.
        var custom = machine with { CodexRuns = 0, Lanes = [], WorktreeBranch = "customslot" };
        Assert.Equal(1, Shared(10, custom, [Plain("customslot", 11, "marker") with { TaskIdSent = true }]).RunningLanes());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHeartbeatSentAfterAPreviewTakesTheWorkerButNotTheText(bool sent)
    {
        var machine = Machine() with { CurrentCardId = 22, WorktreeBranch = "codex-1", SampleAt = At(-20), Lanes = [new("codex-1", "working")] };
        FleetWorkPreviewView[] previews = [Plain("codex-1", 11, "marker PR #917") with { TaskIdSent = sent, CapturedAt = Now.AddSeconds(-60) }];
        var gsd = Shared(51, machine, previews);
        Assert.Equal((22, null, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, Rows(gsd)[0].PullNumber, gsd.RunningLanes()));
        Assert.DoesNotContain("marker", AllText(gsd));
        AssertNoWork(Shared(10, machine, previews), exceptCard: 11);

        // A report without a card keeps the project its slot was assigned to when it was captured, until a newer heartbeat
        // shows that the slot has started on a card.
        FleetWorkPreviewView[] reports = [Preview("codex-1", "alpha", "codex", 917, null, Now.AddSeconds(-60))];
        FleetSlotAssignment[] assigned = [Claim(11, "codex-1", -600)];
        var next = Assert.Single(Rows(Shared(51, machine, reports, assigned: assigned)));
        Assert.Equal((22, null), (next.TaskId!.Value, next.PullNumber));
        Assert.Empty(Rows(Shared(10, machine, reports, assigned: assigned, card: Claimed(11, "codex-1", -600))));
        var before = machine with { CurrentCardId = null, WorktreeBranch = null };
        Assert.Empty(Rows(Shared(51, before, reports, assigned: assigned)));
        Assert.Equal(917, Assert.Single(Rows(Shared(10, before, reports, assigned: assigned, card: Claimed(11, "codex-1", -600)))).PullNumber);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<(FleetWorkPreviewStore Store, FixedClock Clock, Func<string, int?, string?, Task> Beat)> StoreAsync(SqliteFileTestFactory factory)
    {
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = new Project { Id = 10, Name = "Ten" }, Tasks = [new TaskItem { Id = 11, Name = "Eleven" }] });
            db.Add(new Feature { Name = "B", Project = new Project { Id = 51, Name = "GSD" }, Tasks = [new TaskItem { Id = 22, Name = "TwentyTwo" }] });
            await db.SaveChangesAsync();
        }
        var clock = new FixedClock(At(0));
        var beats = new FleetHeartbeatStore(factory, clock, new FleetWorkerOptions());
        return (new(factory, clock), clock,
            (lane, card, status) => beats.RecordAsync(new("T00FJLE", null, null, null, 0, 1, lane, card, "test", false, status, null), default));
    }

    private static Task<FleetWorkPreviewView> WriteAsync(
        FleetWorkPreviewStore store, int? card, int seconds, bool sent = false, string machine = "pc:T00FJLE", string text = "output") =>
        store.UpsertAsync(new(machine, "codex-1", card, "terminal", null, text, null, null, null, At(seconds), sent));

    [Theory]
    [InlineData(22, null)]
    [InlineData(null, "card #22")]
    [InlineData(999, "card #22")]
    public async Task TheStoreComparesTheHeartbeatWithTheCaptureTime(int? beatCard, string? status)
    {
        using var factory = new SqliteFileTestFactory();
        var (store, clock, beat) = await StoreAsync(factory);
        Assert.True((await WriteAsync(store, 11, -90, sent: true)).TaskIdSent);
        clock.Now = At(-20);
        await beat("codex-1", beatCard, status);
        clock.Now = At(0);
        // This sample was captured before the heartbeat and only arrives now.
        var delayed = await WriteAsync(store, null, -60);
        Assert.Equal((11, false), (delayed.TaskId, delayed.TaskIdSent));
        Assert.Null((await WriteAsync(store, null, 0)).TaskId);
    }

    [Fact]
    public async Task TheStoreKeepsACardThatAnUnknownHeartbeatCardContradicts()
    {
        using var factory = new SqliteFileTestFactory();
        var (store, _, beat) = await StoreAsync(factory);
        await WriteAsync(store, 11, 0, sent: true);
        await beat("codex-1", 999, "working");
        Assert.Equal(11, (await WriteAsync(store, null, 0)).TaskId);
    }

    [Fact]
    public async Task APcHeartbeatDoesNotClearTheCardOfAVmWithTheSameName()
    {
        using var factory = new SqliteFileTestFactory();
        var (store, _, beat) = await StoreAsync(factory);
        await WriteAsync(store, 11, 0, sent: true, machine: "vm:T00FJLE");
        await WriteAsync(store, 11, 0, sent: true);
        await beat("codex-1", 22, null);
        Assert.Equal(11, (await WriteAsync(store, null, 0, machine: "vm:T00FJLE")).TaskId);
        Assert.Null((await WriteAsync(store, null, 0)).TaskId);
    }

    [Fact]
    public async Task AWriteFromTheFutureIsRejectedAndKeepsTheLastPreview()
    {
        using var factory = new SqliteFileTestFactory();
        var (store, _, _) = await StoreAsync(factory);
        await WriteAsync(store, 11, 0, sent: true, text: "good");
        await Assert.ThrowsAsync<ValidationException>(() => WriteAsync(store, null, 86_400, sent: true, text: "future"));
        await Assert.ThrowsAsync<ValidationException>(() => WriteAsync(store, null, 301, text: "future"));
        var kept = Assert.Single(await store.ListAsync());
        Assert.Equal((11, "good"), (kept.TaskId, kept.TerminalTail));
        // A clock that is only a little ahead is still accepted.
        Assert.Equal("ahead", (await WriteAsync(store, null, 240, text: "ahead")).TerminalTail);
    }

    [Theory]
    [InlineData("runner", null)]
    [InlineData("codex-1", null)]
    [InlineData("runner", 10)]
    [InlineData("codex-1", 10)]
    public void AHeartbeatNamingAReportingLaneOrItsSlotPlacesTheSameWorker(string name, int? pcProject)
    {
        FleetWorkPreviewView[] previews = [Preview("codex-1", "runner", "codex", 71, null)];
        var machine = Machine() with { CurrentCardId = 22, WorktreeBranch = name, Lanes = [new("runner", "working", "PR #84")] };
        FleetBoardModel Board(int project) => pcProject is int only ? OnPcOf(only, project, machine, previews) : Shared(project, machine, previews);
        AssertNoWork(Board(10), exceptCard: 11);
        var gsd = Board(51);
        Assert.Equal((71, 1), (Assert.Single(Rows(gsd)).PullNumber!.Value, gsd.RunningLanes()));
        var single = pcProject is null ? new Dictionary<string, int>() : new Dictionary<string, int> { ["T00FJLE"] = 10 };
        Assert.Equal(51, Assert.Single(FleetLaneReportSet.Place(previews, [], TwoProjects, single, Now, [machine])).ProjectId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALeaseOnASharedLaneNameBelongsToTheSlotWithItsCard(bool reversed)
    {
        FleetWorkPreviewView[] Order(params FleetWorkPreviewView[] previews) => reversed ? [.. previews.Reverse()] : previews;
        FleetTaskLeaseView[] both = [Lease(11, "codex-1", "Codex", -6), Lease(22, "runner", "Codex", -7, 51)];
        var stated = Order(Preview("codex-1", "runner", "codex", 111, 11, Now.AddMinutes(-5)), Preview("codex-2", "runner", "codex", 222, 22, Now.AddMinutes(-5)));
        var cardless = Order(Preview("codex-1", "runner", "codex", 111, null, Now.AddMinutes(-1)), Preview("codex-2", "runner", "codex", 222, null, Now.AddMinutes(-1)));
        FleetSlotAssignment[] assigned = [Claim(11, "codex-1", -240), Claim(22, "codex-2", -120)];
        foreach (var (previews, leases, slots) in new (FleetWorkPreviewView[], FleetTaskLeaseView[], FleetSlotAssignment[])[]
                 {
                     (stated, both, []), (cardless, [Lease(22, "runner", "Codex", -9, 51)], assigned),
                     // Without assignments, the slot that has a lease of its own cannot be the one the name means.
                     (cardless, both, [])
                 })
        {
            var ten = Shared(10, Machine(), previews, leases, slots, slots.Length > 0 ? Claimed(11, "codex-1", -240) : null);
            Assert.Equal(("codex-1", 111), (Assert.Single(Rows(ten)).SlotId, Rows(ten)[0].PullNumber!.Value));
            Assert.DoesNotContain("#222", AllText(ten));
            var gsd = Shared(51, Machine(), previews, leases, slots, slots.Length > 0 ? Claimed(22, "codex-2", -120) : null);
            // The lease places a lane that says it has no card, but gives it none.
            Assert.Equal(("codex-2", 222, ReferenceEquals(previews, stated) ? 22 : null),
                (Assert.Single(Rows(gsd)).SlotId, Rows(gsd)[0].PullNumber!.Value, Rows(gsd)[0].TaskId));
            Assert.DoesNotContain("#111", AllText(gsd));
            Assert.Equal((1, 1), (ten.RunningLanes(), gsd.RunningLanes()));
        }
    }

    [Theory]
    [InlineData(-2880)]
    [InlineData(-11)]
    public void AnOldPreviewDoesNotGiveTodaysInventoryToItsProject(int minutes)
    {
        FleetWorkPreviewView[] old = [Plain("codex-1", 11, "ancient output card #11") with { CapturedAt = Now.AddMinutes(minutes), TaskIdSent = true }];
        var machine = Machine() with { WorktreeBranch = "codex-1", EngineStatus = "current PR #917", Lanes = [new("codex-1", "working", "PR #917")] };
        foreach (var project in new[] { 10, 51 })
        {
            AssertNoWork(Shared(project, machine, old), exceptCard: project == 10 ? 11 : 22);
            Assert.DoesNotContain("917", AllText(Shared(project, machine, old)));
        }
        // On a PC of one project the lane is that project's, but the old card is not its current one.
        Assert.Equal((917, null), (Assert.Single(Rows(OnPcOf(10, 10, machine, old))).PullNumber!.Value, Rows(OnPcOf(10, 10, machine, old))[0].TaskId));
        Assert.Equal((null, 917), Assert.Single(FleetLaneReportSet.Place(old, [], TwoProjects, new Dictionary<string, int>(), Now, [machine])
            .Select(p => (p.ProjectId, p.Report.PullNumber!.Value))));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("work/topic", 0)]
    [InlineData("codex-1", 1)]
    [InlineData(null, 1)]
    public void AHeartbeatCardThatDoesNotExistPlacesNothing(string? branch, int processes)
    {
        var machine = Machine() with
        {
            CurrentCardId = 9989, WorktreeBranch = branch, CodexRuns = processes, EngineStatus = "marker PR #897", Lanes = [new("spare", "idle")]
        };
        foreach (var project in new[] { 10, 51 })
        {
            var model = Shared(project, machine, []);
            AssertNoWork(model, exceptCard: project == 10 ? 11 : 22);
            Assert.DoesNotContain(Assert.Single(model.Org.Computers).Bots, b => b.Preview.FallbackText.Contains("marker"));
        }
        // It is still listed fleet-wide, and a PC of one project keeps the worker, once.
        var listed = Assert.Single(FleetLaneReportSet.Place([], [], TwoProjects, new Dictionary<string, int>(), Now, [machine]));
        Assert.Equal((null, 897, 9989), (listed.ProjectId, listed.Report.PullNumber!.Value, listed.Report.TaskId!.Value));
        Assert.Equal(1, OnPcOf(10, 10, machine, []).RunningLanes());
        // A real card in the text still places it.
        var text = machine with { EngineStatus = "card #22 marker PR #897" };
        AssertNoWork(Shared(10, text, []), exceptCard: 11);
        Assert.Equal(22, Assert.Single(Rows(Shared(51, text, []))).TaskId);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("work/topic", false)]
    [InlineData("customslot", true)]
    [InlineData("codex-1", true)]
    public void ACardNamedInHeartbeatTextCountsLikeASentOne(string? branch, bool olderClaim)
    {
        var machine = Machine() with { CodexRuns = 1, WorktreeBranch = branch, EngineStatus = "card #22 marker PR #897" };
        FleetSlotAssignment[] assigned = olderClaim ? [Claim(11, branch!, -3600)] : [];
        foreach (var pc in new[] { machine, machine with { CurrentCardId = 22 } })
        {
            AssertNoWork(Shared(10, pc, [], assigned: assigned, card: olderClaim ? Claimed(11, branch!, -3600) : null), exceptCard: 11);
            var gsd = Shared(51, pc, [], assigned: assigned);
            Assert.Equal((22, 897, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, Rows(gsd)[0].PullNumber!.Value, gsd.RunningLanes()));
            Assert.Contains("marker", AllText(gsd));
            Assert.Equal([22], Building(gsd));
        }
        // A claim made after the heartbeat takes the slot from either format.
        if (!olderClaim) return;
        FleetSlotAssignment[] later = [Claim(11, branch!, -10)];
        foreach (var pc in new[] { machine, machine with { CurrentCardId = 22 } })
            Assert.DoesNotContain("marker", AllText(Shared(51, pc with { SampleAt = At(-20) }, [], assigned: later)));
    }

    [Fact]
    public void ALaterClaimTakesTheWorkerWithoutThePreviousPullRequest()
    {
        const string previous = "https://github.com/previous/repo/pull/191";
        FleetSlotAssignment[] assigned = [Claim(11, "codex-1", -240), Claim(22, "codex-1", -10)];
        var machine = Machine() with { SampleAt = At(-60), Lanes = [new("codex-1", "working", previous)], CodexRuns = 1 };
        foreach (var pc in new[]
                 {
                     machine with { CurrentCardId = 11, WorktreeBranch = "codex-1", EngineStatus = "PR #191" },
                     machine with { WorktreeBranch = "codex-1", EngineStatus = "PR #191" }, machine
                 })
        {
            var gsd = Shared(51, pc, [], assigned: assigned, card: Claimed(22, "codex-1", -10));
            Assert.Equal((22, null, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, Rows(gsd)[0].PullNumber, gsd.RunningLanes()));
            Assert.DoesNotContain("191", AllText(gsd));
            AssertNoWork(Shared(10, pc, [], assigned: assigned, card: Claimed(11, "codex-1", -240)), exceptCard: 11);
        }
        // An inventory taken after the claim is the new run's. One from before it is not, even when its heartbeat had the card.
        foreach (var (pc, pull) in new[] { (machine with { SampleAt = At(0) }, (int?)191), (machine with { CurrentCardId = 22, WorktreeBranch = "codex-1" }, null) })
            Assert.Equal(pull, Assert.Single(Rows(Shared(51, pc, [], assigned: assigned, card: Claimed(22, "codex-1", -10)))).PullNumber);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(null)]
    public void ALaterClaimReplacesAnEarlierReport(int? reported)
    {
        FleetSlotAssignment[] assigned = [Claim(11, "codex-1", -240), Claim(22, "codex-1", -10)];
        FleetWorkPreviewView[] previews = [Preview("codex-1", "runner", "codex", 711, reported, Now.AddMinutes(-1))];
        var machine = Machine() with { CodexRuns = 1, Lanes = [new("codex-1", "working", "PR #98")] };
        AssertNoWork(Shared(10, machine, previews, assigned: assigned, card: Claimed(11, "codex-1", -240)), exceptCard: 11);
        var gsd = Shared(51, machine, previews, assigned: assigned, card: Claimed(22, "codex-1", -10));
        Assert.Equal((22, 98, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, Rows(gsd)[0].PullNumber!.Value, gsd.RunningLanes()));
        Assert.DoesNotContain("711", AllText(gsd));
        // An assignment without a claim time may only have been edited, so a fresh report outranks it.
        FleetSlotAssignment[] edited = [assigned[0], assigned[1] with { StartKnown = false }];
        Assert.Equal(1, Shared(10, machine, previews, assigned: edited, card: Claimed(11, "codex-1", -240)).RunningLanes());
    }

    [Fact]
    public void AClippedReportKeepsTheCardSentWithIt()
    {
        var clipped = Preview("codex-1", "runner", "codex", 901, null) with { TaskId = 22, TerminalTail = "clipped-output" };
        FleetWorkPreviewView[] sent = [clipped with { TaskIdSent = true }];
        AssertNoWork(OnPcOf(10, 10, Machine(), sent), exceptCard: 11);
        var gsd = OnPcOf(10, 51, Machine(), sent);
        var row = Assert.Single(Rows(gsd));
        Assert.Equal((901, 22, false), (row.PullNumber!.Value, row.TaskId, row.CardUnknown));
        Assert.Equal(22, Assert.Single(gsd.LiveStrip).TaskId);
        Assert.Equal([22], Building(gsd));
        Assert.DoesNotContain(Tiles(gsd), t => t.CanLink);
        var placed = Assert.Single(FleetLaneReportSet.Place(sent, [], TwoProjects, new Dictionary<string, int> { ["T00FJLE"] = 10 }, Now, [Machine()]));
        Assert.Equal((51, 22), (placed.ProjectId, placed.Report.TaskId));
        // A card kept from an earlier update still only gives the project.
        Assert.Null(Assert.Single(Rows(OnPcOf(10, 51, Machine(), [clipped]))).TaskId);
    }

    [Fact]
    public void ObservedWorkWithoutAnOwnerIsListedOnceFleetWide()
    {
        var machine = Machine() with
        {
            CodexRuns = 4, WorktreeBranch = "runner", EngineStatus = "terminal PR #897",
            Lanes = [new("runner", "working"), new("other", "working", "PR #898"), new("mine", "working", "PR #899"), new("spare", "idle", "PR #900")]
        };
        IEnumerable<(string, int?, int?)> Listed(TeamMachine pc, Dictionary<string, int>? single = null) => FleetLaneReportSet.Place(
                [Plain("runner", null, "text"), Plain("texter", null, "PR #901")], [Lease(11, "mine", "Codex")], TwoProjects, single ?? [], Now, [pc])
            .Select(p => (p.Report.LaneName, p.Report.PullNumber, p.ProjectId)).Order();
        Assert.Equal([("mine", 899, 10), ("other", 898, null), ("runner", 897, null), ("texter", 901, null)], Listed(machine));
        // On a PC of one project the same lanes are listed under it. An offline PC or a bare process count shows no lane.
        Assert.Equal([("mine", 899, 10), ("other", 898, 10), ("runner", 897, 10), ("texter", 901, 10)], Listed(machine, new() { ["T00FJLE"] = 10 }));
        Assert.Empty(FleetLaneReportSet.Place([], [], TwoProjects, new Dictionary<string, int>(), Now, [machine with { Reachable = false }]));
        Assert.Empty(FleetLaneReportSet.Place([], [], TwoProjects, new Dictionary<string, int>(), Now, [Machine() with { CodexRuns = 3 }]));
    }

    // Sixth review.

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADelayedSampleReplacesNeitherTheOutputNorTheCard(bool sent)
    {
        using var factory = new SqliteFileTestFactory();
        var (store, clock, _) = await StoreAsync(factory);
        await WriteAsync(store, 11, -90, sent: true, text: "first");
        await WriteAsync(store, 22, -15, sent: true, text: "current PR #922");
        var returned = await WriteAsync(store, sent ? 11 : null, -60, sent, text: "delayed PR #917");
        var kept = Assert.Single(await store.ListAsync());
        foreach (var view in new[] { returned, kept })
            Assert.Equal((22, true, "current PR #922", Now.AddSeconds(-15)), (view.TaskId, view.TaskIdSent, view.TerminalTail, view.CapturedAt));
        AssertNoWork(Shared(10, Machine() with { Lanes = [new("codex-1", "working")] }, [kept]), exceptCard: 11);

        // A clock that ran ahead and was corrected does not block the slot, but its own old samples still lose.
        await WriteAsync(store, 11, 240, sent: true, text: "ahead");
        Assert.Equal("ahead", (await WriteAsync(store, null, 200, sent: true, text: "ahead but older")).TerminalTail);
        clock.Now = At(10);
        Assert.Equal("corrected", (await WriteAsync(store, 22, 10, sent: true, text: "corrected")).TerminalTail);
    }

    [Fact]
    public async Task TheNewestOfConcurrentWritesStays()
    {
        using var factory = new SqliteFileTestFactory();
        var (store, _, _) = await StoreAsync(factory);
        await WriteAsync(store, 11, -90, sent: true);
        await Task.WhenAll(new[] { -20, -5, -40, -10, -30, -60 }.Select(at =>
            Task.Run(() => WriteAsync(store, at == -5 ? 22 : 11, at, sent: true, text: "at " + at))));
        var kept = Assert.Single(await store.ListAsync());
        Assert.Equal((22, "at -5"), (kept.TaskId, kept.TerminalTail));
    }

    private static async Task LeaseSlotAsync(SqliteFileTestFactory factory, int card, string lane, int acquired)
    {
        await using var db = factory.CreateDbContext();
        db.Add(new FleetTaskLease
        {
            TaskId = card, MachineId = "pc:T00FJLE", LaneId = lane, Provider = "Codex", TtlSeconds = 600,
            AcquiredAt = Now.AddSeconds(acquired), HeartbeatAt = Now, ExpiresAt = Now.AddMinutes(8)
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("heartbeat", -50, true)]
    [InlineData("heartbeat", -20, false)]
    [InlineData("lease", -50, true)]
    [InlineData("lease", -20, false)]
    public async Task OnlyEvidenceNewerThanTheSentCardClearsIt(string source, int at, bool kept)
    {
        using var factory = new SqliteFileTestFactory();
        var (store, clock, beat) = await StoreAsync(factory);
        clock.Now = At(-50);
        async Task GiveSlotAsync()
        {
            clock.Now = At(at);
            if (source == "lease") await LeaseSlotAsync(factory, 22, "codex-1", at);
            else await beat("codex-1", 22, null);
            clock.Now = At(0);
        }
        if (at == -50) await GiveSlotAsync();
        clock.Now = At(0);
        await WriteAsync(store, 11, -30, sent: true);
        if (at != -50) await GiveSlotAsync();
        await WriteAsync(store, null, -8, text: "marker PR #917");
        await WriteAsync(store, null, -5, text: "marker PR #917");
        var stored = Assert.Single(await store.ListAsync());
        Assert.Equal((kept ? 11 : null, false), (stored.TaskId, stored.TaskIdSent));

        // The boards agree with the store about whose output this is.
        var machine = source == "lease" ? Machine() with { Lanes = [new("codex-1", "working")] }
            : Machine() with { CurrentCardId = 22, WorktreeBranch = "codex-1", SampleAt = At(at), Lanes = [new("codex-1", "working")] };
        FleetTaskLeaseView[] leases = source == "lease" ? [Lease(22, "codex-1", "Codex", project: 51) with { AcquiredAt = Now.AddSeconds(at) }] : [];
        var gsd = Shared(51, machine, [stored], leases);
        Assert.Equal(!kept, AllText(gsd).Contains("marker"));
        var ten = Shared(10, machine, [stored], leases);
        if (!kept) AssertNoWork(ten, exceptCard: 11);
        else if (source == "heartbeat") Assert.Equal((11, 917, 1), (Assert.Single(Rows(ten)).TaskId!.Value, Rows(ten)[0].PullNumber!.Value, ten.RunningLanes()));
    }

    [Theory]
    [InlineData("heartbeat", "runner", "runner PR #222")]
    [InlineData("heartbeat", "codex-1", "runner PR #222")]
    [InlineData("heartbeat", "runner", null)]
    [InlineData("lease", "runner", "runner PR #222")]
    public async Task ANameThatMeansThisSlotClearsTheOldCard(string source, string name, string? summary)
    {
        using var factory = new SqliteFileTestFactory();
        var (store, clock, beat) = await StoreAsync(factory);
        Task<FleetWorkPreviewView> Write(string slot, int? card, int at, string? line, string text) =>
            store.UpsertAsync(new("pc:T00FJLE", slot, card, "terminal", line, text, null, null, null, At(at), card is not null));
        await Write("codex-1", 11, -90, "runner PR #111", "runner | codex | PR #111 | feat/a | card #11");
        clock.Now = At(-20);
        if (source == "lease") await LeaseSlotAsync(factory, 22, name, -20);
        else await beat(name, 22, "card #22");
        clock.Now = At(0);
        var stored = await Write("codex-1", null, 0, summary, "current-marker PR #222");
        Assert.Null(stored.TaskId);

        var machine = Machine() with { Lanes = [new(name, "working")], CodexRuns = 1 };
        FleetTaskLeaseView[] leases = [];
        if (source == "lease") leases = [Lease(22, name, "Codex", project: 51) with { AcquiredAt = Now.AddSeconds(-20) }];
        else machine = machine with { SampleAt = At(-20), CurrentCardId = 22, WorktreeBranch = name };
        AssertNoWork(Shared(10, machine, [stored], leases), exceptCard: 11);
        var gsd = Shared(51, machine, [stored], leases);
        Assert.Equal((22, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, gsd.RunningLanes()));
        if (summary is null) return;
        Assert.Equal(222, Rows(gsd)[0].PullNumber);
        Assert.Contains("current-marker", AllText(gsd));
    }

    [Fact]
    public async Task ANameThatFitsTwoSlotsClearsNoCard()
    {
        using var factory = new SqliteFileTestFactory();
        var (store, clock, beat) = await StoreAsync(factory);
        Task<FleetWorkPreviewView> Write(string slot, int? card, int at, int pull, bool sent = false) =>
            store.UpsertAsync(new("pc:T00FJLE", slot, card, "terminal", $"runner PR #{pull}", "output", null, null, null, At(at), sent));
        await Write("codex-1", 11, -90, 111, sent: true);
        await Write("codex-2", null, -90, 222, sent: true);
        clock.Now = At(-20);
        await beat("runner", 22, null);
        clock.Now = At(0);
        Assert.Equal(11, (await Write("codex-1", null, -1, 111)).TaskId);
        // Once the other slot has a card of its own, only this one can be meant.
        await Write("codex-2", 11, -1, 222, sent: true);
        Assert.Null((await Write("codex-1", null, 0, 111)).TaskId);
    }

    [Theory]
    [InlineData(30, 32)]
    [InlineData(32, 30)]
    public void ALeaseOnANameOfTwoSlotsTakesNeitherSlotsOutput(int first, int second)
    {
        FleetWorkPreviewView[] previews =
        [
            Preview("codex-1", "runner", "codex", 111, null, Now.AddSeconds(-first)), Preview("codex-2", "runner", "codex", 222, null, Now.AddSeconds(-second))
        ];
        var machine = Machine() with { CodexRuns = 2, Lanes = [new("codex-1", "working"), new("codex-2", "working")] };
        FleetTaskLeaseView[] leases = [Lease(22, "runner", "Codex", project: 51)];
        AssertNoWork(Shared(10, machine, previews, leases), exceptCard: 11);
        var gsd = Shared(51, machine, previews, leases);
        var row = Assert.Single(Rows(gsd));
        Assert.Equal(("runner", 22, null, 1), (row.SlotId, row.TaskId!.Value, row.PullNumber, gsd.RunningLanes()));
        Assert.DoesNotContain("11", AllText(gsd));
        Assert.DoesNotContain("#222", AllText(gsd));
        Assert.Equal([(null, 111, null), (null, 222, null)], FleetLaneReportSet.Place(previews, leases, TwoProjects, new Dictionary<string, int>(), Now, [machine])
            .Select(p => (p.ProjectId, p.Report.PullNumber!.Value, p.Report.TaskId)).OrderBy(p => p.Value));

        // On the project's own PC both lanes show, neither has the card, and the lease is not a third worker.
        var own = OnPcOf(51, 51, machine, previews, leases);
        Assert.Equal([("codex-1", 111, null), ("codex-2", 222, null)], Rows(own).Select(r => (r.SlotId, r.PullNumber!.Value, r.TaskId)).Order());
        Assert.Equal((2, 2), (own.RunningLanes(), Assert.Single(own.Org.Computers).Working));
        Assert.DoesNotContain("PR #", Assert.Single(own.LiveStrip, b => b.TaskId == 22).Preview.FallbackText);

        // An assignment of the card tells which slot is meant. The lane is then this project's, but it still says it has no card.
        var assigned = Shared(51, machine, previews, leases, [Claim(22, "codex-2", -240)], Claimed(22, "codex-2", -240));
        Assert.Equal(("codex-2", 222, null), (Assert.Single(Rows(assigned)).SlotId, Rows(assigned)[0].PullNumber!.Value, Rows(assigned)[0].TaskId));
    }

    [Theory]
    [InlineData("claim", "runner")]
    [InlineData("claim", "codex-1")]
    [InlineData("lease", "runner")]
    [InlineData("lease", "codex-1")]
    [InlineData("heartbeat", "runner")]
    [InlineData("heartbeat", "codex-1")]
    public void LaterWorkNamedAfterTheLaneTakesItsSlot(string source, string name)
    {
        // A heartbeat replaces a report only once that is late.
        FleetWorkPreviewView[] previews = [Preview("codex-1", "runner", "codex", 811, 11, source == "heartbeat" ? Now.AddMinutes(-4) : Now.AddSeconds(-60))];
        var machine = Machine() with { CodexRuns = 1, Lanes = [new("codex-1", "working", "PR #912")] };
        if (source == "heartbeat") machine = machine with { CurrentCardId = 22, WorktreeBranch = name };
        FleetSlotAssignment[] assigned = source == "claim" ? [Claim(11, "codex-1", -240), Claim(22, name, -10)] : [Claim(11, "codex-1", -300)];
        FleetTaskLeaseView[] leases = source == "lease" ? [Lease(22, name, "Codex", project: 51) with { AcquiredAt = Now.AddSeconds(-10) }] : [];
        AssertNoWork(Shared(10, machine, previews, leases, assigned, Claimed(11, "codex-1", -300)), exceptCard: 11);
        var gsd = Shared(51, machine, previews, leases, assigned, source == "claim" ? Claimed(22, name, -10) : null);
        Assert.Equal((22, 912, 1), (Assert.Single(Rows(gsd)).TaskId!.Value, Rows(gsd)[0].PullNumber!.Value, gsd.RunningLanes()));
        Assert.Equal([22], Building(gsd));
        Assert.DoesNotContain("811", AllText(gsd));
        var placed = Assert.Single(FleetLaneReportSet.Place(previews, leases, TwoProjects, new Dictionary<string, int>(), Now, [machine], assigned));
        Assert.Equal((51, "codex-1"), (placed.ProjectId, placed.Report.LaneName));
    }

    [Theory]
    [InlineData(22)]
    [InlineData(null)]
    [InlineData(11)]
    public void AHeartbeatForASiblingSlotDoesNotKeepThePreviousPullRequest(int? beatCard)
    {
        var machine = Machine() with
        {
            CurrentCardId = beatCard, WorktreeBranch = "codex-2", SampleAt = At(-60), CodexRuns = 2,
            Lanes = [new("codex-1", "working", "https://github.com/old/repo/pull/191"), new("codex-2", "working", "PR #292")]
        };
        FleetSlotAssignment[] assigned = [Claim(11, "codex-1", -240), Claim(22, "codex-1", -10)];
        var gsd = Shared(51, machine, [], assigned: assigned, card: Claimed(22, "codex-1", -10));
        var row = Assert.Single(Rows(gsd), r => r.SlotId == "codex-1");
        Assert.Equal((22, null), (row.TaskId!.Value, row.PullNumber));
        Assert.DoesNotContain("191", AllText(gsd));
        Assert.Equal(beatCard == 22 ? 2 : 1, gsd.RunningLanes());
        if (beatCard == 22) Assert.Equal(292, Rows(gsd).Single(r => r.SlotId == "codex-2").PullNumber);
        Assert.DoesNotContain(FleetLaneReportSet.Place([], [], TwoProjects, new Dictionary<string, int>(), Now, [machine], assigned), p => p.Report.PullNumber == 191);
    }

    [Theory]
    [InlineData(-10, true, "codex-1")]
    [InlineData(-60, true, "codex-1")]
    [InlineData(-10, false, "codex-1")]
    [InlineData(-60, false, "codex-1")]
    [InlineData(-10, true, null)]
    [InlineData(-60, true, null)]
    public void TwoCardsOfOneProjectNeverShareAPreviewAfterAHandoff(int captured, bool asId, string? branch)
    {
        var machine = Machine() with
        {
            SampleAt = At(-20), CurrentCardId = 22, WorktreeBranch = branch, EngineStatus = "status-of-22", CodexRuns = 1, Lanes = [new("codex-1", "working")]
        };
        var preview = Plain("codex-1", asId ? 33 : null, (asId ? "" : "card #33 ") + "output-of-33 PR #333") with { TaskIdSent = asId, CapturedAt = Now.AddSeconds(captured) };
        var model = Build([preview], [Card(22), Card(33)], machine, project: 51, machineProject: null, cardProjects: new Dictionary<int, int> { [22] = 51, [33] = 51 });
        var row = Assert.Single(Rows(model));
        var bot = Assert.Single(model.LiveStrip);
        if (captured > -20)
        {
            Assert.Equal((33, 333, 33), (row.TaskId, row.PullNumber, bot.TaskId));
            Assert.Contains("output-of-33", bot.Preview.FallbackText);
            Assert.DoesNotContain("status-of-22", AllText(model));
        }
        else
        {
            Assert.Equal((22, null, 22), (row.TaskId, row.PullNumber, bot.TaskId));
            Assert.Equal("status-of-22", bot.Preview.FallbackText);
        }
        Assert.Equal([row.TaskId!.Value], Building(model));
    }

    [Theory]
    [InlineData("p51 runner PR #889")]
    [InlineData(null)]
    public async Task AClearedCardIsNotRestoredFromAnOlderHeartbeat(string? summary)
    {
        using var factory = new SqliteFileTestFactory();
        var (store, clock, beat) = await StoreAsync(factory);
        clock.Now = At(-20);
        await beat("codex-1", 22, "card #22");
        clock.Now = At(0);
        await WriteAsync(store, 22, -10, sent: true);
        Task<FleetWorkPreviewView> Write(int at, bool sent) =>
            store.UpsertAsync(new("pc:T00FJLE", "codex-1", null, "terminal", summary, "new run PR #889", null, null, null, At(at), sent));
        var machine = Machine() with
        {
            CurrentCardId = 22, WorktreeBranch = "codex-1", EngineStatus = "card #22", SampleAt = At(-20), CodexRuns = 1, Lanes = [new("codex-1", "working")]
        };
        // The clear also holds for later previews that leave the card out.
        foreach (var stored in new[] { await Write(-5, true), await Write(-3, false) })
        {
            Assert.Equal((null, true), (stored.TaskId, stored.CardCleared));
            AssertNoWork(Shared(10, machine, [stored]), exceptCard: 11);
            var gsd = Shared(51, machine, [stored]);
            Assert.Equal((null, 889, 1), (Assert.Single(Rows(gsd)).TaskId, Rows(gsd)[0].PullNumber!.Value, gsd.RunningLanes()));
            Assert.Null(Assert.Single(gsd.LiveStrip).TaskId);
            if (summary is not null) Assert.False(Rows(gsd)[0].CardUnknown);
        }
        // A heartbeat sent after the clear knows better than a preview that says nothing about the card.
        var later = await store.FindForLaneAsync("pc:T00FJLE", "codex-1");
        Assert.Equal(22, Assert.Single(Rows(Shared(51, machine with { SampleAt = At(-4) }, [later!]))).TaskId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWorkerNeverShowsThePreviewOfAnotherMachine(bool vm)
    {
        var desk = Machine() with { CurrentCardId = 11, WorktreeBranch = "codex-1", EngineStatus = "desk-status", CodexRuns = 1 };
        var other = vm ? new TeamMachine("T00FJLE", true) { IsVm = true } : desk with { Name = "Demo", EngineStatus = "demo-status" };
        var preview = Plain("codex-1", 11, "other-terminal PR #919") with { MachineId = other.Key, TaskIdSent = true, Key = other.Key + "/codex-1" };
        var model = FleetBoardComposer.Build(Input([preview], [Card(11)]) with { Machines = [desk, other], MachineProjects = new Dictionary<string, int>(), CardProjects = TwoProjects });
        Assert.Equal("desk-status", Assert.Single(model.LiveStrip, b => b.MachineId == desk.Key).Preview.FallbackText);
        Assert.Equal(vm ? 1 : 2, model.LiveStrip.Count);
        if (!vm) Assert.Contains("other-terminal", model.LiveStrip.Single(b => b.MachineId == other.Key).Preview.FallbackText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(10)]
    public void TheFleetListCombinesWhatTheInventoryAndThePreviewKnow(int? single)
    {
        var projects = single is int only ? new Dictionary<string, int> { ["T00FJLE"] = only } : [];
        FleetPlacedLane Listed(string? reference, string output, int seconds = 0) => Assert.Single(FleetLaneReportSet.Place(
            [Plain("runner", null, output) with { CapturedAt = Now.AddSeconds(seconds) }], [], TwoProjects, projects, Now,
            [Machine() with { Lanes = [new("runner", "working", reference)] }]));
        Assert.Equal((single, 891), (Listed(null, "tail PR #891").ProjectId, Listed(null, "tail PR #891").Report.PullNumber!.Value));
        Assert.Equal(912, Listed("PR #912", "tail").Report.PullNumber);
        // When both name one, the order is that of the boards: a fresh preview, then the inventory, then a late preview.
        Assert.Equal(891, Listed("PR #912", "tail PR #891").Report.PullNumber);
        Assert.Equal(912, Listed("PR #912", "tail PR #891", -300).Report.PullNumber);
    }

    [Fact]
    public void ObservedWorkIsListedUnderTheProjectOfItsBoard()
    {
        IEnumerable<(int?, string, int?, int?)> Listed(TeamMachine pc, FleetTaskLeaseView[]? leases = null, FleetSlotAssignment[]? assigned = null, int? single = null) =>
            FleetLaneReportSet.Place([], leases ?? [], TwoProjects, single is int only ? new Dictionary<string, int> { ["T00FJLE"] = only } : [], Now, [pc], assigned)
                .Select(p => (p.ProjectId, p.Report.LaneName, p.Report.PullNumber, p.Report.TaskId)).Order();
        var beat = Machine() with { CodexRuns = 1, WorktreeBranch = "runner", EngineStatus = "working on PR #897" };
        Assert.Equal([(null, "runner", 897, null)], Listed(beat));
        Assert.Equal([(51, "runner", 897, null)], Listed(beat, single: 51));
        Assert.Equal([(51, "runner", 897, 22)], Listed(beat with { CurrentCardId = 22 }));
        Assert.Equal([(51, "heartbeat", 897, 22)], Listed(beat with { CurrentCardId = 22, WorktreeBranch = null, CodexRuns = 0 }));
        // One row per lane, however many sources know it, and each lane under its own project.
        var two = Machine() with { CodexRuns = 2, WorktreeBranch = "a", CurrentCardId = 22, EngineStatus = "PR #897", Lanes = [new("a", "working"), new("b", "working", "PR #5")] };
        Assert.Equal([(10, "b", 5, 11), (51, "a", 897, 22)], Listed(two, [Lease(11, "b", "Codex")]));
        Assert.Equal([(10, "b", 5, 11), (51, "a", 897, 22)], Listed(two, assigned: [Claim(11, "b", -60)]));
        // A heartbeat for no lane in particular is about the lane of its project that has no card, if there is one.
        Assert.Equal([(10, "b", 5, 11), (51, "a", 897, 22)], Listed(two with { WorktreeBranch = null }, assigned: [Claim(11, "b", -60)], single: 51));
        Assert.Equal(2, Listed(two with { WorktreeBranch = null, CurrentCardId = null }, single: 51).Count());
    }

    [Fact]
    public void BranchLabelsAreRepairedForDisplayOnly()
    {
        var preview = Preview("codex-1", "alpha", "codex", 123, null);
        preview = preview with { TerminalTail = preview.TerminalTail!.Replace("fix/lane-alpha", "fix/AΓÇôH") };
        var model = Build([preview], []);
        Assert.Equal("fix/A–H", Assert.Single(Rows(model)).Branch);
        Assert.Equal("PR #123 · fix/A–H", Assert.Single(Tiles(model)).Title);
        Assert.Equal("PR #123 · fix/A–H", Assert.Single(model.LiveStrip).StatusLine);
        // Senders without the header line get the same repair, and what was sent stays as it was.
        var plain = Assert.Single(Rows(Build([Plain("codex-1", null, "PR #7\nbranch fix/AΓÇôH")], [], Machine() with { Lanes = [new("codex-1", "working")] })));
        Assert.Equal("fix/A–H", plain.Branch);
        Assert.Equal("fix/AΓÇôH", FleetLaneReportSet.Parse(preview)!.Branch);
    }

    private static FleetWorkPreviewView Plain(string slot, int? card, string output) =>
        new(1, "pc:T00FJLE", slot, card, "terminal", null, output, null, null, false, Now, "pc%3AT00FJLE/" + slot);

    private static void AssertNoWork(FleetBoardModel model, int? exceptCard = null)
    {
        Assert.Empty(Rows(model));
        Assert.Empty(model.LiveStrip);
        Assert.DoesNotContain(Tiles(model), t => t.TaskId is null || t.TaskId != exceptCard);
        Assert.Equal(0, model.RunningLanes());
    }

    private static IEnumerable<int> Building(FleetBoardModel model) =>
        model.Columns.Single(c => c.Column == FleetBoardColumn.Building).Tiles.Select(t => t.TaskId ?? 0).Order();

    private static FleetBoardModel Build(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<TaskItem> cards, TeamMachine? machine = null,
        IReadOnlyList<FleetTaskLeaseView>? leases = null,
        IReadOnlyDictionary<int, IReadOnlyList<FleetBoardLink>>? links = null,
        int project = 10, int? machineProject = 10, IReadOnlyDictionary<int, int>? cardProjects = null) =>
        FleetBoardComposer.Build(Input(previews, cards, machine, leases, links, project, machineProject, cardProjects));

    private static FleetBoardInput Input(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<TaskItem> cards, TeamMachine? machine = null,
        IReadOnlyList<FleetTaskLeaseView>? leases = null,
        IReadOnlyDictionary<int, IReadOnlyList<FleetBoardLink>>? links = null,
        int project = 10, int? machineProject = 10, IReadOnlyDictionary<int, int>? cardProjects = null) =>
        new FleetBoardInput(
            new Project { Id = project, Name = "Project " + project }, cards, [machine ?? Machine()],
            leases ?? [], previews, links ?? new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now)
        {
            CardProjects = cardProjects ?? new Dictionary<int, int>(),
            MachineProjects = machineProject is int only
                ? new Dictionary<string, int> { ["T00FJLE"] = only } : new Dictionary<string, int>()
        };

    private static IReadOnlyList<FleetLaneRow> Rows(FleetBoardModel model) => Assert.Single(model.LanePcs).Rows;

    private static IEnumerable<FleetBoardTile> Tiles(FleetBoardModel model) => model.Columns.SelectMany(c => c.Tiles);

    private static TeamMachine Machine() => new("T00FJLE", true)
    {
        SampleAt = new DateTimeOffset(Now), FromHeartbeat = true
    };

    private static TaskItem Card(int id) => new()
    {
        Id = id, Name = "Card " + id, Status = WorkStatus.InProgress, CreatedAt = Now.AddDays(-1), UpdatedAt = Now
    };

    private static FleetTaskLeaseView Lease(int taskId, string lane, string provider, int acquired = -4, int project = 10) =>
        new(taskId, taskId, project, "pc:T00FJLE", lane, provider, 600, Now.AddMinutes(acquired), Now, Now.AddMinutes(8));

    private static FleetWorkPreviewView Preview(
        string slot, string lane, string engine, int pull, int? card, DateTime? at = null) =>
        new(1, "pc:T00FJLE", slot, card, "terminal", $"{lane} PR #{pull}",
            $"{lane} | {engine} | PR #{pull} | fix/lane-{lane} | {(card is int id ? $"card #{id}" : "no linked card")}\noutput",
            null, null, false, at ?? Now, "pc%3AT00FJLE/" + slot);
}
