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
            Assert.Equal(("Claude", 11), (same.Engine, same.TaskId!.Value));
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
        Assert.Single(Rows(FleetBoardComposer.Build(Input([], [], machine, project: 52, machineProject: null) with { EnabledProjects = enabled })));
    }

    [Fact]
    public void WorkOnThisProjectsCardShowsEvenOnAPcAssignedElsewhere()
    {
        var machine = Machine() with { CodexRuns = 2, Lanes = [new("codex-1", "working"), new("codex-2", "working")] };
        var model = Build([], [Card(11)], machine, [Lease(11, "codex-1", "Codex")], machineProject: 51);
        Assert.Equal(11, Assert.Single(Rows(model)).TaskId);
        Assert.Equal(1, model.WorkingCount);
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
            Assert.Equal(1, ten.WorkingCount);
            var gsd = Build(previews, [Card(22)], leases: leases, project: 51, machineProject: null, cardProjects: TwoProjects);
            Assert.Equal(22, Assert.Single(Rows(gsd)).TaskId);
            Assert.Equal(1, gsd.WorkingCount);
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
        Assert.Equal(1, model.WorkingCount);
    }

    [Fact]
    public void AHeartbeatFromAnotherSlotOnTheSameCardIsASecondWorker()
    {
        var machine = Machine() with { CurrentCardId = 11, WorktreeBranch = "codex-2" };
        foreach (var pc in new[] { machine, machine with { CodexRuns = 2, Lanes = [new("codex-1", "working"), new("codex-2", "working")] } })
        {
            var model = Build([Preview("codex-1", "alpha", "codex", 7, 11)], [Card(11)], pc);
            Assert.Equal([("alpha", 11, true), ("codex-2", 11, true)], Rows(model).Select(r => (r.LaneName, r.TaskId!.Value, r.SharedCard)));
            Assert.Equal(2, model.WorkingCount);
            Assert.Equal(["codex-1", "codex-2"], Assert.Single(Tiles(model)).Chips!.Select(c => c.Label).Order());
        }

        // The same slot, lane name or branch is the reporting lane itself.
        foreach (var name in new[] { "codex-1", "alpha", "fix/lane-alpha", "fix/other" })
            Assert.Equal(1, Build([Preview("codex-1", "alpha", "codex", 7, 11)], [Card(11)], machine with { WorktreeBranch = name }).WorkingCount);
    }

    [Fact]
    public void AClippedReportKeepsAnotherSlotsHeartbeat()
    {
        var clipped = Preview("codex-1", "alpha", "codex", 7, null) with { TerminalTail = "rest of the output" };
        var machine = Machine() with { CurrentCardId = 22, WorktreeBranch = "codex-2" };
        var model = Build([clipped], [Card(22)], machine);
        Assert.Equal([("alpha", null), ("codex-2", 22)], Rows(model).Select(r => (r.LaneName, r.TaskId)));
        Assert.Equal(2, model.WorkingCount);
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
        Assert.Equal(2, model.WorkingCount);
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
        Assert.Equal(beat is null ? (0, 1) : (1, 0), (ten.WorkingCount, gsd.WorkingCount));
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
        Assert.Equal(1, ten.WorkingCount);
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
            Assert.Equal(1, ten.WorkingCount);
            Assert.Equal([11], Building(ten));
            AssertNoWork(Shared(51, machine, old, assigned: all, card: theirs), exceptCard: 22);
        }

        // A preview sent after the assignment is newer evidence.
        var fresh = Plain("codex-1", 22, "new output") with { CapturedAt = Now };
        mine.UpdatedAt = Now.AddMinutes(-5);
        all[0] = FleetSlotAssignment.From(mine, 10, Now)!;
        var pc = Machine() with { Lanes = [new("codex-1", "working")] };
        AssertNoWork(Shared(10, pc, [fresh], assigned: all, card: mine), exceptCard: 11);
        Assert.Equal(1, Shared(51, pc, [fresh], assigned: all, card: theirs).WorkingCount);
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
        Assert.Equal(1, gsd.WorkingCount);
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
        Assert.Equal(1, gsd.WorkingCount);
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
        Assert.Equal((2, 2), (model.WorkingCount, model.LiveStrip.Count));
        Assert.Equal(["codex-1", "codex-2"], Assert.Single(Tiles(model)).Chips!.Select(c => c.Label).Order());

        // The leased lane's own slot or branch is not a second worker.
        foreach (var name in new[] { "codex-1", "fix/x", "hotfix" })
            Assert.Equal(1, Build([], [Card(11)], machine with { WorktreeBranch = name, CodexRuns = 1 }, [Lease(11, "codex-1", "Codex")]).WorkingCount);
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
        Assert.Equal((22, 1), (Assert.Single(gsd.LiveStrip).TaskId!.Value, gsd.WorkingCount));
        Assert.Equal([22], Building(gsd));
    }

    [Fact]
    public void AProcessCountDoesNotRedrawAWorkerPlacedOnAnotherProject()
    {
        FleetWorkPreviewView[] previews = [Plain("codex-1", 22, "output")];
        AssertNoWork(Shared(10, Machine() with { CodexRuns = 1 }, previews), exceptCard: 11);
        Assert.Equal(22, Assert.Single(Shared(51, Machine() with { CodexRuns = 1 }, previews).LiveStrip).TaskId);
        // A second process has no known project, so it stays visible, under an id that is not the other project's lane.
        var second = Plain("codex-2", 22, "output");
        Assert.Equal("codex-1", Assert.Single(Shared(10, Machine() with { CodexRuns = 2 }, [second]).LiveStrip).LaneId);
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
        Assert.Equal((1, 1), (model.WorkingCount, model.LiveStrip.Count));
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

    private static FleetWorkPreviewView Plain(string slot, int? card, string output) =>
        new(1, "pc:T00FJLE", slot, card, "terminal", null, output, null, null, false, Now, "pc%3AT00FJLE/" + slot);

    private static void AssertNoWork(FleetBoardModel model, int? exceptCard = null)
    {
        Assert.Empty(Rows(model));
        Assert.Empty(model.LiveStrip);
        Assert.DoesNotContain(Tiles(model), t => t.TaskId is null || t.TaskId != exceptCard);
        Assert.Equal(0, model.WorkingCount);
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
