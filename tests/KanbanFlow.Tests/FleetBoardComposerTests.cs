using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetBoardComposerTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 4, 0, 0, DateTimeKind.Utc);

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
            Task(5, "Done today", WorkStatus.Done)
        };
        tasks[4].CompletedAt = Now.AddHours(-2);
        var leases = new[]
        {
            Lease(2, "pc:Dell", "De-codex-1", "Codex"),
            Lease(3, "pc:Dell", "De-claude-1", "Claude")
        };
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>>
        {
            [3] = [new("https://github.com/brew/topia/pull/12", "PR #12", "open", "pending")],
            [4] = [new("https://github.com/brew/topia/pull/13", "PR #13", "open", "fail")]
        };

        var model = FleetBoardComposer.Build(Input(project, tasks, leases, links));
        Assert.Equal(FleetBoardColumn.Ready, ColumnOf(model, 1));
        Assert.Equal(FleetBoardColumn.Building, ColumnOf(model, 2));
        Assert.Equal(FleetBoardColumn.Building, FleetBoardComposer.MapColumn(
            Task(2, "Building card", WorkStatus.Todo, "Dell · Codex · De-codex-1"),
            Lease(2, "pc:Dell", "De-codex-1", "Codex"), [], null, Now, null));
        Assert.Equal(FleetBoardColumn.Checking, ColumnOf(model, 3));
        Assert.Equal(FleetBoardColumn.NeedsYou, ColumnOf(model, 4));
        Assert.Equal(FleetBoardColumn.Done, ColumnOf(model, 5));
        Assert.Equal(FleetBoardColumn.Checking, ColumnOf(model, 6));
        Assert.Equal("Needs you", model.Columns.Single(c => c.Column == FleetBoardColumn.NeedsYou).Title);
    }

    [Fact]
    public void KeysEveryTileByTaskIdAndCapsReadyAtTwelve()
    {
        var tasks = Enumerable.Range(1, 14).Select(i => Task(i, "Ready " + i, WorkStatus.Todo)).ToArray();
        var model = FleetBoardComposer.Build(Input(Project(), tasks, [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>()));
        var ready = model.Columns.Single(c => c.Column == FleetBoardColumn.Ready);
        Assert.Equal(12, ready.Tiles.Count);
        Assert.Equal(2, ready.HiddenCount);
        Assert.All(ready.Tiles, tile => Assert.Equal(FleetBoardComposer.TileKey(tile.TaskId!.Value), tile.Key));
        Assert.Equal("task-1", ready.Tiles[0].Key);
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
        Assert.Equal("Dell · De-claude-1", row.Label);
        Assert.Equal("claude", row.EngineColor);
        var fallback = FleetBoardComposer.PreviewFallback(preview, 9, "Quiet card");
        Assert.Equal("terminal", fallback.Kind);
        Assert.Equal("tail line", fallback.FallbackText);
        var diffOnly = preview with { TerminalTail = null, Kind = "diff" };
        Assert.Equal("diff --git", FleetBoardComposer.PreviewFallback(diffOnly, 9, "Quiet card").FallbackText);
        var textOnly = preview with { TerminalTail = null, DiffSummary = null, Kind = "text" };
        Assert.Equal("summary", FleetBoardComposer.PreviewFallback(textOnly, 9, "Quiet card").FallbackText);
        Assert.Equal("Working on #9", FleetBoardComposer.PreviewFallback(null, 9, "Quiet card").FallbackText);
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
        Assert.Equal("Keep PRs small.", Assert.Single(model.MemoryLines));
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
}
