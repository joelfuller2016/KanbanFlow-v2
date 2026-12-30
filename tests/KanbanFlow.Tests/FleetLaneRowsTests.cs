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
        Assert.Equal(("nightrev1", null, 9, 12), (cut.LaneName, cut.Engine, cut.PullNumber, cut.TaskId));

        var plain = Preview("lane", "x", "codex", 9, 12) with { SummaryText = "live", TerminalTail = "a | b\nc" };
        Assert.Null(FleetLaneReportSet.Parse(plain));
        Assert.Null(FleetLaneReportSet.Parse(plain with { SummaryText = null, TerminalTail = null }));
    }

    private static FleetBoardModel Build(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<TaskItem> cards, TeamMachine? machine = null,
        IReadOnlyList<FleetTaskLeaseView>? leases = null,
        IReadOnlyDictionary<int, IReadOnlyList<FleetBoardLink>>? links = null) =>
        FleetBoardComposer.Build(new(new Project { Id = 10, Name = "BrewTopia" }, cards, [machine ?? Machine()],
            leases ?? [], previews, links ?? new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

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

    private static FleetTaskLeaseView Lease(int taskId, string lane, string provider) =>
        new(taskId, taskId, 10, "pc:T00FJLE", lane, provider, 600, Now.AddMinutes(-4), Now, Now.AddMinutes(8));

    private static FleetWorkPreviewView Preview(
        string slot, string lane, string engine, int pull, int? card, DateTime? at = null) =>
        new(1, "pc:T00FJLE", slot, card, "terminal", $"{lane} PR #{pull}",
            $"{lane} | {engine} | PR #{pull} | fix/lane-{lane} | {(card is int id ? $"card #{id}" : "no linked card")}\noutput",
            null, null, false, at ?? Now, "pc%3AT00FJLE/" + slot);
}
