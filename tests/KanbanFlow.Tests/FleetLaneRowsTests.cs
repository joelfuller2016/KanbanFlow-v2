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
        Assert.Equal(3, model.WorkingCount);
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
        Assert.Equal(1, ten.WorkingCount);

        var gsd = Build(previews, [], machine, project: 51, machineProject: null, cardProjects: cardProjects);
        var row = Assert.Single(Rows(gsd));
        Assert.Equal(("byHeader", 8), (row.LaneName, row.PullNumber!.Value));
        Assert.Equal(1, gsd.WorkingCount);
        Assert.Equal("codex-2", Assert.Single(gsd.LiveStrip).LaneId);
        Assert.Equal("PR #8 · fix/y", Assert.Single(Tiles(gsd)).Title);

        var other = Build(previews, [], machine, project: 99, machineProject: null, cardProjects: cardProjects);
        AssertNoWork(other);
        Assert.Equal(3, Assert.Single(other.LanePcs).UnmatchedProcesses);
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
            Assert.Equal(2, model.WorkingCount);
            Assert.Equal([11, 22], Building(model));
        }

        // The reporting lane's own heartbeat names its branch, which identifies no other lane.
        var own = Build(previews, cards, heartbeat with { WorktreeBranch = "fix/lane-alpha" });
        Assert.Equal(11, Assert.Single(Rows(own)).TaskId);
        Assert.Equal(1, own.WorkingCount);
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
        Assert.Equal(1, model.WorkingCount);
        Assert.Equal(("Claude", 11), (Assert.Single(model.LiveStrip).Engine, model.LiveStrip[0].TaskId!.Value));
        Assert.Equal([11], Building(model));
    }

    [Fact]
    public void ALeaseUnderTheLaneNameIsTheSameLaneAsItsReport()
    {
        var model = Build([Preview("codex-5", "alpha", "claude", 7, 11)], [Card(11)], leases: [Lease(11, "alpha", "Claude")]);
        Assert.Single(Rows(model));
        Assert.Single(model.LiveStrip);
        Assert.Equal(1, model.WorkingCount);
    }

    [Fact]
    public void TwoLeasesOnOneSlotAreOneLaneOnItsNewestCard()
    {
        var model = Build([], [Card(11), Card(22)],
            leases: [Lease(11, "codex-1", "Codex", -6), Lease(22, "codex-1", "Codex", -1)]);
        Assert.Equal(22, Assert.Single(Rows(model)).TaskId);
        Assert.Equal(1, model.WorkingCount);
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
        Assert.Equal(1, moved.WorkingCount);
        Assert.Equal([22], Building(moved));

        var reused = Build(Moved(-2, 0), cards, leases: [Lease(33, "codex-1", "Claude", -1)]);
        Assert.Equal([22, 33], Rows(reused).Select(r => r.TaskId!.Value).Order());
        Assert.Equal(2, reused.WorkingCount);
        Assert.Equal([22, 33], Building(reused));

        foreach (var card in new[] { 11, 33 })
        {
            var expired = Build(Moved(-30, -20), cards, leases: [Lease(card, "codex-1", "Codex", -1)]);
            Assert.Equal(card, Assert.Single(Rows(expired)).TaskId);
            Assert.Equal(1, expired.WorkingCount);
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

        var bot = Assert.Single(model.LiveStrip);
        Assert.Equal(shown ? 501 : null, bot.TaskId);
        Assert.Equal(shown, bot.Preview.SummaryText?.Contains("payroll", StringComparison.Ordinal) == true
            || bot.Preview.FallbackText?.Contains("payroll", StringComparison.Ordinal) == true);
    }

    private static void AssertNoWork(FleetBoardModel model)
    {
        Assert.Empty(Rows(model));
        Assert.Empty(model.LiveStrip);
        Assert.Empty(Tiles(model));
        Assert.Equal(0, model.WorkingCount);
    }

    private static IEnumerable<int> Building(FleetBoardModel model) =>
        model.Columns.Single(c => c.Column == FleetBoardColumn.Building).Tiles.Select(t => t.TaskId ?? 0).Order();

    private static FleetBoardModel Build(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<TaskItem> cards, TeamMachine? machine = null,
        IReadOnlyList<FleetTaskLeaseView>? leases = null,
        IReadOnlyDictionary<int, IReadOnlyList<FleetBoardLink>>? links = null,
        int project = 10, int? machineProject = 10, IReadOnlyDictionary<int, int>? cardProjects = null) =>
        FleetBoardComposer.Build(new FleetBoardInput(
            new Project { Id = project, Name = "Project " + project }, cards, [machine ?? Machine()],
            leases ?? [], previews, links ?? new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now)
        {
            CardProjects = cardProjects ?? new Dictionary<int, int>(),
            MachineProjects = machineProject is int only
                ? new Dictionary<string, int> { ["T00FJLE"] = only } : new Dictionary<string, int>()
        });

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
