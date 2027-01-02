using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetBoardComposerTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 4, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void BotDecisionPreservesFailedChecksInOwnerCount()
    {
        const string url = "https://github.com/brew/topia/pull/13";
        var input = Input(Project(), [Task(4, "Failed checks", WorkStatus.Review)],
            [Lease(4, "pc:Dell", "De-codex-2", "Codex")],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>> { [4] = [new(url, "PR #13", "open", "fail")] });
        var model = FleetBoardComposer.Build(input with
        {
            Decisions = new Dictionary<int, FleetDecision> { [4] = FleetDecision.Decide("review", true, false, null, null, url, "open") }
        });
        var tile = Assert.Single(model.Columns.SelectMany(c => c.Tiles));
        Assert.True(tile.NeedsYou);
        Assert.Equal("QA failed", tile.NeedsYouReason);
        Assert.Equal(1, model.NeedsYouCount);
    }

    [Fact]
    public void MapsCardsOntoReadyBuildingCheckingNeedsYouAndDone()
    {
        var project = Project();
        var tasks = new[]
        {
            Task(1, "Ready card", WorkStatus.Todo),
            Task(2, "Building card", WorkStatus.Todo, "Dell · Codex · De-codex-1"),
            Task(3, "Checking card", WorkStatus.InProgress, "Dell · Claude · De-claude-1"),
            Task(4, "Failed checks", WorkStatus.Review, "Dell · Codex · De-codex-2"),
            Task(6, "In review", WorkStatus.Review, "Dell · Claude · De-claude-2"),
            Task(5, "Done today", WorkStatus.Done),
            Task(7, "Queued card", WorkStatus.Todo)
        };
        tasks[5].CompletedAt = Now.AddHours(-2);
        var leases = new[]
        {
            Lease(2, "pc:Dell", "De-codex-1", "Codex"),
            Lease(3, "pc:Dell", "De-claude-1", "Claude"),
            Lease(4, "pc:Dell", "De-codex-2", "Codex"),
            Lease(6, "pc:Dell", "De-claude-2", "Claude")
        };
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>>
        {
            [3] = [new("https://github.com/brew/topia/pull/12", "PR #12", "open", "pending")],
            [4] = [new("https://github.com/brew/topia/pull/13", "PR #13", "open", "fail")]
        };
        var queue = new[]
        {
            QueueItem(7, 1, "queued", "build"),
            QueueItem(5, 0, "done", "build")
        };

        var model = FleetBoardComposer.Build(Input(project, tasks, leases, links) with { Dispatches = queue });
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 1);
        Assert.Equal(FleetBoardColumn.Queued, ColumnOf(model, 7));
        Assert.Equal(FleetBoardColumn.Building, ColumnOf(model, 2));
        Assert.Equal(FleetBoardColumn.Building, FleetBoardComposer.MapColumn(
            Task(2, "Building card", WorkStatus.Todo, "Dell · Codex · De-codex-1"),
            Lease(2, "pc:Dell", "De-codex-1", "Codex"), [], null, Now, null));
        Assert.Equal(FleetBoardColumn.Review, ColumnOf(model, 3));
        Assert.Equal(FleetBoardColumn.Review, ColumnOf(model, 4));
        Assert.True(model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == 4).NeedsYou);
        Assert.Equal(FleetBoardColumn.Done, ColumnOf(model, 5));
        Assert.Equal(FleetBoardColumn.Review, ColumnOf(model, 6));
        Assert.Equal(4, model.WorkingCount);
        Assert.Equal("Queued", model.Columns.Single(c => c.Column == FleetBoardColumn.Queued).Title);
        Assert.Equal(0, model.Columns.Single(c => c.Column == FleetBoardColumn.Qa).TotalCount);
        Assert.Equal(0, model.Columns.Single(c => c.Column == FleetBoardColumn.Deploy).TotalCount);
    }

    [Fact]
    public void KeysEveryTileByTaskIdAndCapsReadyAtTwelve()
    {
        var tasks = Enumerable.Range(1, 14).Select(i => Task(i, "Ready " + i, WorkStatus.Todo)).ToArray();
        var queue = Enumerable.Range(1, 14).Select(i => QueueItem(i, i, "queued", "build")).ToArray();
        var model = FleetBoardComposer.Build(Input(Project(), tasks, [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>()) with { Dispatches = queue });
        var ready = model.Columns.Single(c => c.Column == FleetBoardColumn.Queued);
        Assert.Equal(14, ready.Tiles.Count);
        Assert.Equal(2, ready.HiddenCount);
        Assert.All(ready.Tiles, tile => Assert.Equal(FleetBoardComposer.TileKey(tile.TaskId!.Value), tile.Key));
        Assert.Equal("task-1", ready.Tiles[0].Key);
        Assert.Equal(12, FleetBoardComposer.DisplayTiles(ready, expanded: false, searching: false).Count);
        Assert.Equal(14, FleetBoardComposer.DisplayTiles(ready, expanded: true, searching: false).Count);
        Assert.Equal(14, FleetBoardComposer.DisplayTiles(ready, expanded: false, searching: true).Count);
        Assert.Contains(ready.Tiles, t => t.TaskId == 13);
        Assert.Contains(ready.Tiles, t => t.TaskId == 14);
    }

    [Fact]
    public void ClearsCachedPreviewWhenTheLaneSwitchesToText()
    {
        var shown = new Dictionary<string, string> { ["pc:Dell/De-codex-1"] = "/api/fleet/work-preview/old" };
        Assert.True(FleetBoardComposer.ClearShownPreviewIfNoImage(shown, "pc:Dell/De-codex-1", null));
        Assert.Empty(shown);
        shown["pc:Dell/De-codex-1"] = "/api/fleet/work-preview/old";
        Assert.False(FleetBoardComposer.ClearShownPreviewIfNoImage(shown, "pc:Dell/De-codex-1", "/api/fleet/work-preview/new"));
        Assert.Equal("/api/fleet/work-preview/old", shown["pc:Dell/De-codex-1"]);
    }

    [Fact]
    public void FreshHeartbeatCurrentCardCountsAsBuildingWithoutALease()
    {
        var tasks = new[] { Task(1816, "Live heartbeat card", WorkStatus.InProgress, "Dell · Codex · GP-codex-2") };
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                CurrentCardId = 1816
            }
        };
        var model = FleetBoardComposer.Build(Input(Project(), tasks, [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), machines));
        var tile = model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == 1816);
        Assert.Equal(FleetBoardColumn.Building, tile.Column);
        Assert.False(tile.Quiet);
        Assert.Equal(model.WorkingHere.Count, model.WorkingCount);
        Assert.Equal(model.WorkingHere.Count, model.AgentCount);
        Assert.Equal(1, model.WorkingCount);
        Assert.Equal(0, model.IdleCount);
        Assert.Equal(0, model.NeedsYouCount);
        Assert.Contains(model.WorkingHere, row => row.Label.Contains("Dell", StringComparison.Ordinal));
        Assert.Contains(model.LiveStrip, bot => bot.TaskId == 1816 && bot.Active);

        var staleMachines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now.AddMinutes(-10)), FromHeartbeat = true, Reachable = true,
                CurrentCardId = 1816
            }
        };
        var stale = FleetBoardComposer.Build(Input(Project(), tasks, [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), staleMachines));
        Assert.DoesNotContain(stale.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 1816);
    }

    [Fact]
    public void IdleAndStoppedRosterLanesAreNotCountedAsWorking()
    {
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("De-codex-1", "idle"), new("De-claude-1", "stopped"), new("De-codex-2", "working")]
            }
        };
        var model = FleetBoardComposer.Build(Input(Project(), [], [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), machines));
        Assert.DoesNotContain(model.WorkingHere, row => row.Label.Contains("De-codex-1", StringComparison.Ordinal));
        Assert.DoesNotContain(model.WorkingHere, row => row.Label.Contains("De-claude-1", StringComparison.Ordinal));
        Assert.Contains(model.WorkingHere, row => row.Label.Contains("De-codex-2", StringComparison.Ordinal));
        Assert.DoesNotContain(model.LiveStrip, bot => bot.LaneId is "De-codex-1" or "De-claude-1");
        Assert.Contains(model.LiveStrip, bot => bot.LaneId == "De-codex-2" && bot.Active);
        var dell = Assert.Single(model.Org.Computers);
        Assert.Equal(1, dell.Working);
        Assert.Contains(dell.Bots, bot => bot.LaneId == "De-codex-1" && !bot.Active);
        Assert.Contains(dell.Bots, bot => bot.LaneId == "De-claude-1" && !bot.Active);
        Assert.Contains(dell.Bots, bot => bot.LaneId == "De-codex-2" && bot.Active);
    }

    [Fact]
    public void PrefersTheNewestOpenPullRequestOverAnOlderClosedLink()
    {
        var tasks = new[] { Task(4, "Replacement PR", WorkStatus.InProgress, "Dell · Codex · De-codex-1") };
        var leases = new[] { Lease(4, "pc:Dell", "De-codex-1", "Codex") };
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>>
        {
            [4] =
            [
                new("https://github.com/brew/topia/pull/10", "PR #10", "closed", "pass"),
                new("https://github.com/brew/topia/pull/12", "PR #12", "open", "fail"),
                new("https://github.com/brew/topia/pull/11", "PR #11", "open", "pending")
            ]
        };
        var model = FleetBoardComposer.Build(Input(Project(), tasks, leases, links));
        var tile = model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == 4);
        Assert.Equal("PR #12", tile.PullRequest?.Label);
        Assert.Equal("fail", tile.PullRequest?.Checks);
        Assert.Equal(FleetBoardColumn.Review, tile.Column);
        Assert.True(tile.NeedsYou);
    }

    [Fact]
    public void BuildsOrgChartFromPcToBotsToWorkAndCollapsesOfflinePcs()
    {
        var tasks = new[] { Task(8, "Lane work", WorkStatus.InProgress, "Dell · Codex · De-codex-1") };
        var leases = new[] { Lease(8, "pc:Dell", "De-codex-1", "Codex") };
        var machines = new TeamMachine[]
        {
            new("Dell", true) { SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true, CpuPercent = 22, RamGb = 32, FreeGb = 16, DiskGb = 40, CodexRuns = 1 },
            new("Acer", false) { FromHeartbeat = true }
        };
        var model = FleetBoardComposer.Build(Input(Project(), tasks, leases, new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), machines));
        Assert.Equal("Joel", model.Org.OwnerName);
        var dell = Assert.Single(model.Org.Computers, p => p.Name == "Dell");
        Assert.True(dell.Online);
        Assert.False(dell.Collapsed);
        var bot = Assert.Single(dell.Bots);
        Assert.Equal("De-codex-1", bot.LaneId);
        Assert.Equal(8, bot.TaskId);
        Assert.Equal("codex", bot.EngineColor);
        var acer = Assert.Single(model.Org.Computers, p => p.Name == "Acer");
        Assert.False(acer.Online);
        Assert.True(acer.Collapsed);
        Assert.Empty(acer.Bots);
    }

    [Fact]
    public void SidebarRowsMarkQuietBotsAndPreviewFallsBackToTerminalThenDiffThenText()
    {
        var tasks = new[] { Task(9, "Quiet card", WorkStatus.InProgress, "Dell · Claude · De-claude-1") };
        var stale = new FleetTaskLeaseView(1, 9, 10, "pc:Dell", "De-claude-1", "Claude", 600,
            Now.AddMinutes(-20), Now.AddMinutes(-10), Now.AddMinutes(5));
        var preview = new FleetWorkPreviewView(1, "pc:Dell", "De-claude-1", 9, "terminal",
            "summary", "tail line", "diff --git", null, false, Now, "pc:Dell/De-claude-1");
        var model = FleetBoardComposer.Build(Input(Project(), tasks, [stale],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), previews: [preview]));
        var row = Assert.Single(model.WorkingHere);
        Assert.True(row.Quiet);
        Assert.Equal(FleetBoardColumn.Building, ColumnOf(model, 9));
        var quietTile = model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == 9);
        Assert.True(quietTile.Quiet);
        Assert.True(quietTile.NeedsYou);
        Assert.Equal("Quiet — check this lane", quietTile.StatusLine);
        Assert.Equal("Dell · De-claude-1", row.Label);
        Assert.Equal("claude", row.EngineColor);
        var fallback = FleetBoardComposer.PreviewFallback(preview, 9, "Quiet card");
        Assert.Equal("terminal", fallback.Kind);
        Assert.Equal("tail line", fallback.FallbackText);
        var diffOnly = preview with { TerminalTail = null, Kind = "diff" };
        Assert.Equal("diff --git", FleetBoardComposer.PreviewFallback(diffOnly, 9, "Quiet card").FallbackText);
        var textOnly = preview with { TerminalTail = null, DiffSummary = null, Kind = "text" };
        Assert.Equal("summary", FleetBoardComposer.PreviewFallback(textOnly, 9, "Quiet card").FallbackText);
        Assert.Equal("Quiet card", FleetBoardComposer.PreviewFallback(null, 9, "Quiet card").FallbackText);
        var pictured = preview with { HasImage = true };
        Assert.Contains("%3A", FleetBoardComposer.PreviewFallback(pictured, 9, "Quiet card").ImageSrc);
    }

    [Fact]
    public void GoalAndMemoryComeFromProjectTextAndSharedNotes()
    {
        var project = Project();
        project.Description = "Ship the brewery board. Then rest.";
        var memory = new[]
        {
            new FleetMemoryNoteView(1, 10, "Keep PRs small.", "Longer note", "Joel", null, null, Now, Now, null)
        };
        var model = FleetBoardComposer.Build(Input(project, [], [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), memory: memory));
        Assert.Equal("Ship the brewery board.", model.Goal);

        project.Description = "<!-- kanbanflow-sync -->\nShip the brewery board without losing human decisions.";
        var commented = FleetBoardComposer.Build(Input(project, [], [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>()));
        Assert.Equal("Ship the brewery board without losing human decisions.", commented.Goal);
        Assert.DoesNotContain("<!", commented.Goal);

        project.Description = "<!-- kanbanflow-sync -->";
        project.Goals = "<p>Keep the <strong>board</strong> honest.</p>";
        var markup = FleetBoardComposer.Build(Input(project, [], [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>()));
        Assert.Contains("Keep the board honest", markup.Goal);
        Assert.DoesNotContain("<", markup.Goal);

        project.Description = "Synced from https://github.com/joelfuller2016/KanbanFlow-v2. Then rest.";
        var urlGoal = FleetBoardComposer.Build(Input(project, [], [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>()));
        Assert.Equal("Synced from https://github.com/joelfuller2016/KanbanFlow-v2.", urlGoal.Goal);
        Assert.NotEqual("Synced from https://github.", urlGoal.Goal);
        Assert.Contains("https://github.com/joelfuller2016/KanbanFlow-v2", urlGoal.Goal);
        var note = Assert.Single(model.MemoryNotes);
        Assert.Equal(1, note.Id);
        Assert.Equal("Keep PRs small.", note.Title);
        Assert.Equal("Longer note", note.Content);
        Assert.Equal("Keep PRs small.", note.Summary);
    }

    [Fact]
    public void TwoLeasesOnTheSameLaneGetUniqueRenderKeys()
    {
        var tasks = new[]
        {
            Task(11, "First lane card", WorkStatus.InProgress, "Dell · Codex · De-codex-1"),
            Task(12, "Second lane card", WorkStatus.InProgress, "Dell · Codex · De-codex-1")
        };
        var leases = new[]
        {
            Lease(11, "pc:Dell", "De-codex-1", "Codex"),
            Lease(12, "pc:Dell", "De-codex-1", "Codex")
        };
        var model = FleetBoardComposer.Build(Input(Project(), tasks, leases, new Dictionary<int, IReadOnlyList<FleetBoardLink>>()));
        var dell = Assert.Single(model.Org.Computers, p => p.Name == "Dell");
        Assert.Equal(2, dell.Bots.Count);
        Assert.Equal(2, dell.Bots.Select(b => b.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(dell.Bots, b => b.Key == "pc:Dell/De-codex-1" && b.TaskId == 11);
        Assert.Contains(dell.Bots, b => b.Key == "pc:Dell/De-codex-1/12" && b.TaskId == 12);
        Assert.Equal(2, model.WorkingHere.Select(r => r.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(2, model.LiveStrip.Select(b => b.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void MemoryKeepsEveryNoteIdAndFullContent()
    {
        var memory = Enumerable.Range(1, 5).Select(i => new FleetMemoryNoteView(
            i, 10, $"Note {i} title. Extra title sentence.",
            $"Full body {i}. Second sentence stays available.\nKeep this line.",
            "Joel", null, null, Now, Now, null)).ToArray();
        var model = FleetBoardComposer.Build(Input(Project(), [], [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), memory: memory));
        Assert.Equal(5, model.MemoryNotes.Count);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, model.MemoryNotes.Select(n => n.Id));
        Assert.All(model.MemoryNotes, note =>
        {
            Assert.Contains("Second sentence stays available.", note.Content);
            Assert.Contains("Keep this line.", note.Content);
            Assert.Equal($"Note {note.Id} title.", note.Summary);
        });
        Assert.Equal(4, FleetBoardComposer.MemoryPreviewCap);
    }

    [Fact]
    public void HeartbeatCurrentCardAttachesOnlyToTheMatchingLane()
    {
        var tasks = new[] { Task(1816, "Live heartbeat card", WorkStatus.InProgress, "Dell · Codex · lane-b") };
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                CurrentCardId = 1816, WorktreeBranch = "lane-b",
                Lanes = [new("lane-a", "working"), new("lane-b", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:Dell", "other-lane", 1816, "terminal",
            "card preview", "secret tail", null, null, false, Now, "pc:Dell/other-lane");
        var model = FleetBoardComposer.Build(Input(Project(), tasks, [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), machines, previews: [preview]));
        var dell = Assert.Single(model.Org.Computers);
        var laneA = Assert.Single(dell.Bots, b => b.LaneId == "lane-a");
        var laneB = Assert.Single(dell.Bots, b => b.LaneId == "lane-b");
        Assert.Null(laneA.TaskId);
        Assert.Equal(1816, laneB.TaskId);
        Assert.DoesNotContain("secret tail", laneA.Preview.FallbackText);
        Assert.DoesNotContain("secret tail", laneB.Preview.FallbackText);
        Assert.DoesNotContain(dell.Bots, b => b.LaneId == "other-lane");
        Assert.Equal(1, dell.Bots.Count(b => b.TaskId == 1816));
        var shared = Assert.Single(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 1816);
        Assert.Equal(1, shared.Chips?.Count ?? 1);
    }

    [Fact]
    public void SavedPreviewDoesNotReviveALaneMissingFromTheCurrentReport()
    {
        var tasks = new[] { Task(1816, "Old preview card", WorkStatus.InProgress, "Dell · Codex · old-lane") };
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("lane-a", "idle")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:Dell", "old-lane", 1816, "terminal",
            "stale preview", "old tail", null, null, false, Now.AddHours(-2), "pc:Dell/old-lane");
        var model = FleetBoardComposer.Build(Input(Project(), tasks, [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), machines, previews: [preview]));
        var dell = Assert.Single(model.Org.Computers);
        Assert.DoesNotContain(dell.Bots, b => b.LaneId == "old-lane");
        Assert.DoesNotContain(model.LiveStrip, b => b.LaneId == "old-lane");
        Assert.Equal(0, model.WorkingCount);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 1816);
    }

    [Fact]
    public void RecentHeartbeatStillPromotesAPreviewLaneNamedByThatHeartbeat()
    {
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                WorktreeBranch = "ghost-lane",
                Lanes = [new("lane-a", "idle")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:Dell", "ghost-lane", null, "terminal",
            "PR #42", "ghost tail", null, null, false, Now, "pc:Dell/ghost-lane");
        var model = FleetBoardComposer.Build(Input(Project(), [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), machines, previews: [preview]));
        var ghost = Assert.Single(model.LiveStrip, b => b.LaneId == "ghost-lane");
        Assert.True(ghost.Active);
        Assert.Equal("ghost tail", ghost.Preview.FallbackText);
    }

    [Fact]
    public void MarkdownPullRequestUrlDropsPunctuationAfterTheNumber()
    {
        var bot = new FleetBoardBot(
            "pc:Dell/lane-a", "pc:Dell", "Dell", "lane-a", "Claude", "#e08a3c",
            "Working", Now, false, true, true, null,
            new FleetBoardPreview("terminal", null, null, null, "lane-a", Now));
        var preview = new FleetWorkPreviewView(1, "pc:Dell", "lane-a", null, "terminal",
            "[PR #42](https://github.com/acme/app/pull/42)", null, null, null, false, Now, "pc:Dell/lane-a");
        var identity = FleetBoardComposer.IdentityOf(bot, null, preview, useHeartbeatBranch: false);
        Assert.Equal(42, identity.PullNumber);
        Assert.Equal("https://github.com/acme/app/pull/42", identity.PullUrl);
        Assert.DoesNotContain(")", identity.PullUrl);
    }

    [Fact]
    public void PreviewCloseTagDoesNotBecomeTheTileTitle()
    {
        var bot = new FleetBoardBot(
            "pc:Dell/codex-5", "pc:Dell", "Dell", "codex-5", "Codex", "#7fd1a0",
            "Working", Now, false, true, true, null,
            new FleetBoardPreview("terminal", null, null, null, "codex-5", Now));
        var preview = new FleetWorkPreviewView(1, "pc:Dell", "codex-5", null, "terminal",
            "</article>", "<article>still working</article>\n</article>", null, null, false, Now, "pc:Dell/codex-5");
        var identity = FleetBoardComposer.IdentityOf(bot, null, preview, useHeartbeatBranch: false);
        Assert.Null(identity.Branch);
        Assert.Null(identity.Title);
        Assert.DoesNotContain("</article>", identity.Title ?? "");
    }

    [Fact]
    public void WorkingAndIdleCountsUseTheSameRunningBotsAsWorkingHere()
    {
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("lane-a", "working"), new("lane-b", "idle")]
            }
        };
        var leases = new[] { Lease(2, "pc:Dell", "lane-a", "Codex") };
        var tasks = new[] { Task(2, "Leased card", WorkStatus.InProgress, "Dell · Codex · lane-a") };
        var model = FleetBoardComposer.Build(Input(Project(), tasks, leases,
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), machines));
        Assert.Equal(model.WorkingHere.Count, model.WorkingCount);
        Assert.Equal(1, model.WorkingCount);
        Assert.Equal(1, model.AgentCount);
        Assert.Equal(1, model.IdleCount);
        Assert.Equal(model.WorkingCount + model.IdleCount,
            model.Org.Computers.SelectMany(pc => pc.Bots).Count());
    }

    [Fact]
    public void GitHubFetchTaskIdsSkipOldReviewCardsAndKeepPipelineAndRunningLanes()
    {
        var tasks = new[]
        {
            Task(1, "Queued card", WorkStatus.Todo),
            Task(2, "Leased card", WorkStatus.InProgress, "Dell · Codex · lane-a"),
            Task(3, "Heartbeat card", WorkStatus.InProgress),
            Task(4, "Running lane card", WorkStatus.Review, "Dell · Claude · lane-b"),
            Task(5, "Old review card", WorkStatus.Review),
            Task(6, "Idle assigned card", WorkStatus.InProgress, "Dell · Codex · lane-c")
        };
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                CurrentCardId = 3,
                Lanes = [new("lane-a", "working"), new("lane-b", "working"), new("lane-c", "idle")]
            }
        };
        var ids = FleetBoardComposer.GitHubFetchTaskIds(
            tasks,
            [QueueItem(1, 1, "queued", "build")],
            [Lease(2, "pc:Dell", "lane-a", "Codex")],
            machines,
            10,
            Now);
        Assert.Equal([1, 2, 3, 4], ids.OrderBy(id => id).ToArray());
        Assert.DoesNotContain(5, ids);
        Assert.DoesNotContain(6, ids);
    }

    [Fact]
    public void UnmatchedHeartbeatCardStaysOnASingleHeartbeatNode()
    {
        var tasks = new[] { Task(1816, "Live heartbeat card", WorkStatus.InProgress) };
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                CurrentCardId = 1816,
                Lanes = [new("lane-a", "working"), new("lane-b", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:Other", "lane-x", 1816, "terminal",
            "card preview", "secret tail", null, null, false, Now, "pc:Other/lane-x");
        var model = FleetBoardComposer.Build(Input(Project(), tasks, [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), machines, previews: [preview]));
        var dell = Assert.Single(model.Org.Computers);
        Assert.All(dell.Bots.Where(b => b.LaneId is "lane-a" or "lane-b"), bot =>
        {
            Assert.Null(bot.TaskId);
            Assert.DoesNotContain("secret tail", bot.Preview.FallbackText);
        });
        var heartbeat = Assert.Single(dell.Bots, b => b.TaskId == 1816);
        Assert.Equal("heartbeat", heartbeat.LaneId);
        Assert.DoesNotContain("secret tail", heartbeat.Preview.FallbackText);
    }

    private static FleetBoardColumn ColumnOf(FleetBoardModel model, int taskId) =>
        model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == taskId).Column;

    private static Project Project() => new() { Id = 10, Name = "BrewTopia", Description = "Run the factory." };

    private static TaskItem Task(int id, string name, WorkStatus status, string? assignee = null) => new()
    {
        Id = id, Name = name, Status = status, FeatureId = 1, Assignee = assignee, UpdatedAt = Now, CreatedAt = Now
    };

    private static FleetTaskLeaseView Lease(int taskId, string machine, string lane, string provider) =>
        new(taskId, taskId, 10, machine, lane, provider, 600, Now.AddMinutes(-4), Now, Now.AddMinutes(8));

    private static FleetBoardInput Input(
        Project project,
        IReadOnlyList<TaskItem> tasks,
        IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyDictionary<int, IReadOnlyList<FleetBoardLink>> links,
        IReadOnlyList<TeamMachine>? machines = null,
        IReadOnlyList<FleetWorkPreviewView>? previews = null,
        IReadOnlyList<FleetMemoryNoteView>? memory = null) =>
        new(project, tasks, machines ?? [new TeamMachine("Dell", true) { FromHeartbeat = true, Reachable = true, SampleAt = new DateTimeOffset(Now) }],
            leases, previews ?? [], links, memory ?? [], null, Now);

    private static FleetWorkQueueItemView QueueItem(int taskId, int position, string status, string stage) =>
        new(taskId, 10, taskId, position, "owner", Now, null, null, null, status,
            null, null, null, null, "Card " + taskId, stage, "dev", null);
}
