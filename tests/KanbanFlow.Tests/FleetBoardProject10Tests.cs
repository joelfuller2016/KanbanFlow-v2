using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetBoardProject10Tests
{
    private static readonly DateTime Now = new(2026, 12, 30, 7, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Project10FixtureKeepsWorkingCountOnRunningBotsAndRealBlockers()
    {
        var input = Project10Fixture();
        var model = FleetBoardComposer.Build(input);

        Assert.Equal(model.WorkingHere.Count, model.WorkingCount);
        Assert.Equal(model.WorkingHere.Count, model.AgentCount);
        Assert.Equal(5, model.WorkingCount);
        Assert.Equal(9, model.IdleCount);
        Assert.Equal(5, model.LiveStrip.Count);
        Assert.All(model.LiveStrip, bot => Assert.True(bot.Active));
        Assert.DoesNotContain(model.WorkingHere, row => row.Label.Contains("idle", StringComparison.OrdinalIgnoreCase));

        var building = Column(model, FleetBoardColumn.Building);
        Assert.Equal(5, building.TotalCount);
        Assert.Equal(new int?[] { 1901, 1902, 1903, 1904, 1905 }, building.Tiles.Select(t => t.TaskId).OrderBy(id => id));
        Assert.All(building.Tiles, tile => Assert.Equal(FleetBoardColumn.Building, tile.Column));

        var review = Column(model, FleetBoardColumn.Review);
        Assert.Equal(0, review.TotalCount);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId is >= 2001 and <= 2004);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId is >= 3000 and < 4200);

        Assert.Equal(0, model.NeedsYouCount);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId is >= 2101 and <= 2104);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 1);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId is >= 5000);
        Assert.Equal(0, Column(model, FleetBoardColumn.Queued).TotalCount);
        Assert.Equal(0, model.StaleReservationCount);

        var done = Column(model, FleetBoardColumn.Done);
        Assert.Equal(0, done.TotalCount);
        Assert.DoesNotContain(done.Tiles, t => t.TaskId == 2201);
        Assert.DoesNotContain(done.Tiles, t => t.TaskId == 101);

        var host = Assert.Single(model.Org.Computers, p => p.Name == "T00FJLE");
        Assert.True(host.Online);
        Assert.Equal(5, host.Bots.Count(b => b.Active));
        Assert.Equal(9, host.Bots.Count(b => !b.Active));
        Assert.Contains(host.Bots, b => b.TaskId == 1901);
        Assert.Equal(3, model.Org.Computers.Count(p => !p.Online));
        Assert.Contains(model.Org.Computers, p => p.Name == "Acer" && !p.Online);
        Assert.Contains(model.Org.Computers, p => p.Name == "GamingPC" && !p.Online);
        Assert.Contains(model.Org.Computers, p => p.Name == "StreamPC" && !p.Online);

        Assert.All(model.LiveStrip, bot =>
        {
            Assert.False(string.IsNullOrWhiteSpace(bot.Preview.FallbackText));
            Assert.Null(bot.Preview.ImageSrc);
        });
    }

    [Fact]
    public void RunningLaneWithoutACardShowsAnUnknownBuildingTile()
    {
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                ClaudeRuns = 1,
                Lanes = [new("T00-claude-1", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [], machines, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        Assert.Equal(model.WorkingHere.Count, model.WorkingCount);
        Assert.Equal(1, model.WorkingCount);
        Assert.Equal(0, model.IdleCount);
        var building = Column(model, FleetBoardColumn.Building);
        var tile = Assert.Single(building.Tiles);
        Assert.Null(tile.TaskId);
        Assert.Equal("Working · card unknown", tile.Title);
    }

    [Fact]
    public void PromotionKeepsApprovalAndQuietLeaseCardsInNeedsYou()
    {
        var approval = Task(41, "Needs approval", WorkStatus.InProgress, "T00FJLE · Claude · T00-claude-1");
        var quiet = Task(42, "Quiet lease", WorkStatus.InProgress, "T00FJLE · Claude · T00-claude-2");
        var leases = new[]
        {
            new FleetTaskLeaseView(41, 41, 10, "T00FJLE", "T00-claude-1", "Claude", 600,
                Now.AddMinutes(-4), Now, Now.AddMinutes(8)),
            new FleetTaskLeaseView(42, 42, 10, "T00FJLE", "T00-claude-2", "Claude", 600,
                Now.AddMinutes(-20), Now.AddMinutes(-10), Now.AddMinutes(5))
        };
        var readiness = new Dictionary<int, TaskReadinessResult>
        {
            [41] = new(ReadinessPolicy.Off, false, false, true, 1, ["Waiting for Joel"], [], new PlanDriftResult(false, [], false, []))
        };
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("T00-claude-1", "working"), new("T00-claude-2", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [approval, quiet], machines, leases, [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], readiness, Now));

        Assert.Equal(FleetBoardColumn.Building, ColumnOf(model, 41));
        Assert.Equal(FleetBoardColumn.Building, ColumnOf(model, 42));
        var approvalTile = model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == 41);
        Assert.True(approvalTile.NeedsYou);
        Assert.Equal("Decision needed", approvalTile.NeedsYouReason);
        var quietTile = model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == 42);
        Assert.True(quietTile.Quiet);
        Assert.True(quietTile.NeedsYou);
        Assert.Equal("Quiet — check this lane", quietTile.StatusLine);
        Assert.Contains(Column(model, FleetBoardColumn.Building).Tiles, t => t.TaskId is 41 or 42);
        Assert.Equal(2, model.NeedsYouCount);
    }

    [Fact]
    public void FreshHeartbeatDoesNotMoveARecentlyDoneCardOutOfDone()
    {
        var done = Task(51, "Just finished", WorkStatus.Done, "T00FJLE · Claude · T00-claude-1");
        done.CompletedAt = Now.AddMinutes(-8);
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                CurrentCardId = 51, WorktreeBranch = "T00-claude-1",
                Lanes = [new("T00-claude-1", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [done], machines, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        Assert.Equal(FleetBoardColumn.Done, ColumnOf(model, 51));
        Assert.DoesNotContain(Column(model, FleetBoardColumn.Building).Tiles, t => t.TaskId == 51);
        Assert.Contains(Column(model, FleetBoardColumn.Done).Tiles, t => t.TaskId == 51);
    }

    [Fact]
    public void FailedPreviewImagesLeaveTheLayoutSoFallbackTextCanShow()
    {
        var css = RepositorySource.Read("src/KanbanFlow/Components/Shared/FleetBoardDashboard.razor.css");
        var js = RepositorySource.Read("src/KanbanFlow/wwwroot/js/fleet-board.js");
        Assert.Contains(".preview img[hidden]", css, StringComparison.Ordinal);
        Assert.Contains("display: none", css, StringComparison.Ordinal);
        Assert.Contains("img.hidden = true", js, StringComparison.Ordinal);
        Assert.Contains("img.style.display = \"none\"", js, StringComparison.Ordinal);
        Assert.Contains("img.onload", js, StringComparison.Ordinal);
        Assert.Contains("img.hidden = false", js, StringComparison.Ordinal);
        Assert.Contains("img.style.display = \"\"", js, StringComparison.Ordinal);
    }

    [Fact]
    public void RunningLaneKeepsItsNeedsYouCardAndDoesNotAddAnUnknownTile()
    {
        var blocked = Blocked(71, "Blocked lane card");
        blocked.Assignee = "T00FJLE · Claude · T00-claude-1";
        blocked.UpdatedAt = Now.AddMinutes(-15);
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("T00-claude-1", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [blocked], machines, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        Assert.Equal(FleetBoardColumn.Building, ColumnOf(model, 71));
        var blockedTile = model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == 71);
        Assert.True(blockedTile.NeedsYou);
        Assert.Equal("Blocked", blockedTile.NeedsYouReason);
        var bot = Assert.Single(model.LiveStrip);
        Assert.Equal(71, bot.TaskId);
        Assert.Contains("#71", bot.StatusLine, StringComparison.Ordinal);
        Assert.DoesNotContain(Column(model, FleetBoardColumn.Building).Tiles, t => t.Title == "Working · card unknown");
        Assert.Equal(1, Column(model, FleetBoardColumn.Building).TotalCount);
        var orgBot = Assert.Single(Assert.Single(model.Org.Computers).Bots, b => b.LaneId == "T00-claude-1");
        Assert.Equal(71, orgBot.TaskId);
    }

    [Fact]
    public void RateLimitedFreshLeaseLandsInNeedsYouWithTheQuietWarning()
    {
        var task = Task(81, "Rate limited card", WorkStatus.InProgress, "T00FJLE · Claude · T00-claude-1");
        var lease = new FleetTaskLeaseView(81, 81, 10, "T00FJLE", "T00-claude-1", "Claude", 600,
            Now.AddMinutes(-2), Now, Now.AddMinutes(8));
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                RateLimited = true,
                Lanes = [new("T00-claude-1", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [task], machines, [lease], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        Assert.Equal(FleetBoardColumn.Building, ColumnOf(model, 81));
        var tile = model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == 81);
        Assert.True(tile.Quiet);
        Assert.True(tile.NeedsYou);
        Assert.Equal("Quiet — check this lane", tile.StatusLine);
        Assert.Contains(Column(model, FleetBoardColumn.Building).Tiles, t => t.TaskId == 81);
        Assert.Equal(FleetBoardColumn.Building, FleetBoardComposer.MapColumn(
            task, lease, [], machines[0], Now, null));
    }

    [Fact]
    public void RunningLaneIgnoresStaleReservationsAndPicksTheNewestCurrentCard()
    {
        var stale = Task(61, "Old reservation", WorkStatus.Todo, "T00FJLE · Claude · T00-claude-1", Now.AddDays(-12));
        var oldReview = Task(62, "Old review", WorkStatus.Review, "T00FJLE · Claude · T00-claude-1", Now.AddDays(-30));
        var older = Task(63, "Older current", WorkStatus.InProgress, "T00FJLE · Claude · T00-claude-2", Now.AddHours(-3));
        var newer = Task(64, "Newer current", WorkStatus.InProgress, "T00FJLE · Claude · T00-claude-2", Now.AddMinutes(-20));
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("T00-claude-1", "working"), new("T00-claude-2", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [stale, oldReview, older, newer], machines, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        var building = Column(model, FleetBoardColumn.Building);
        Assert.Contains(building.Tiles, t => t.TaskId == 64);
        Assert.DoesNotContain(building.Tiles, t => t.TaskId is 61 or 62 or 63);
        Assert.Contains(building.Tiles, t => t.TaskId is null && t.Title == "Working · card unknown");
        Assert.Contains(building.Tiles, t => t.TaskId == 64);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId is 61 or 62 or 63);
    }

    [Fact]
    public void UnknownPullRequestsDoNotMoveCardsIntoChecking()
    {
        var tasks = new[]
        {
            Task(8, "Unknown PR", WorkStatus.Todo, updated: Now.AddDays(-20))
        };
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>>
        {
            [8] = [new("https://github.com/brew/topia/pull/88", "PR #88", "unknown", null)]
        };
        var model = FleetBoardComposer.Build(Input(tasks, links));
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 8);
        Assert.Equal(0, Column(model, FleetBoardColumn.Review).TotalCount);
    }

    [Fact]
    public void UnavailablePullRequestsLeaveOldReviewsAndOpenWorkOutOfChecking()
    {
        var tasks = new[]
        {
            Task(81, "Old unknown review", WorkStatus.Review, updated: Now.AddDays(-20)),
            Task(82, "Unknown PR in progress", WorkStatus.InProgress, updated: Now.AddHours(-2)),
            Task(83, "Recent review", WorkStatus.Review, updated: Now.AddDays(-1))
        };
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>>
        {
            [81] = [new("https://github.com/joelfuller2016/brewtopia-paylocity-genius-integration/pull/81", "PR #81", "unknown", null)],
            [82] = [new("https://github.com/joelfuller2016/brewtopia-paylocity-genius-integration/pull/82", "PR #82", "unknown", null)]
        };
        var model = FleetBoardComposer.Build(Input(tasks, links));
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId is 81 or 82 or 83);
        Assert.Equal(0, Column(model, FleetBoardColumn.Review).TotalCount);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.StatusLine == "PR status unavailable");
    }

    [Fact]
    public void GitHubReadFailureNamesTheAllowlistAndMarksThePullUnknown()
    {
        var badge = new FleetBoardLink(
            "https://github.com/joelfuller2016/brewtopia-paylocity-genius-integration/pull/9",
            "PR #9", "open", null);
        var reason = FleetBoardGitHubStatus.Reason(
            "joelfuller2016",
            "brewtopia-paylocity-genius-integration",
            new GitHubRepoNotApprovedException("joelfuller2016", "brewtopia-paylocity-genius-integration"));
        Assert.Equal(
            "joelfuller2016/brewtopia-paylocity-genius-integration: GitHub reads are limited to repositories on the server allowlist.",
            reason);
        var unknown = FleetBoardGitHubStatus.MarkUnknown(badge);
        Assert.Equal("unknown", unknown.State);
        Assert.True(FleetBoardGitHubStatus.IsPull(unknown));

        var snapshot = new GitHubReadSnapshot(
            "joelfuller2016",
            "brewtopia-paylocity-genius-integration",
            new GitHubCacheMeta(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true, 0, "GitHub API returned 404."),
            [], [], []);
        var explained = FleetBoardGitHubStatus.SnapshotReason(snapshot);
        Assert.Contains("GITHUB_TOKEN", explained, StringComparison.Ordinal);
        Assert.Contains("repo read access", explained, StringComparison.Ordinal);
        Assert.Contains("joelfuller2016/brewtopia-paylocity-genius-integration", explained, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", explained, StringComparison.Ordinal);
        Assert.DoesNotContain("GitHub API returned 404.", explained, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingPreviewUsesTerminalTailThenHeartbeatStatusThenRunningLine()
    {
        var terminal = FleetBoardComposer.PreviewFallback(
            new FleetWorkPreviewView(1, "pc:T00FJLE", "T00-claude-1", 1901, "terminal",
                null, "building page\nwaiting on tests", null, null, false, Now, "pc:T00FJLE/T00-claude-1"),
            1901, "Claude running · card #1901 · 4s");
        Assert.Equal("building page\nwaiting on tests", terminal.FallbackText);

        var heartbeat = FleetBoardComposer.ReadablePreviewText("ok", null, "Claude", true, Now.AddSeconds(-4), Now);
        Assert.Equal("ok", heartbeat);
        Assert.Equal(
            "Claude running · no card reported · 4s",
            FleetBoardComposer.ReadablePreviewText(null, null, "Claude", true, Now.AddSeconds(-4), Now));

        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now.AddSeconds(-4)), FromHeartbeat = true, Reachable = true,
                EngineStatus = "editing checkout",
                Lanes = [new("T00-claude-1", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [], machines, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        var bot = Assert.Single(model.LiveStrip);
        Assert.Null(bot.Preview.ImageSrc);
        Assert.Equal("editing checkout", bot.Preview.FallbackText);
        Assert.Contains("Working · card unknown", Column(model, FleetBoardColumn.Building).Tiles.Select(t => t.Title));

        var assigned = Task(1901, "Live lane", WorkStatus.InProgress, "T00FJLE · Claude · T00-claude-1", Now);
        var linked = BuildOnOwnPcs(new(
            Project(), [assigned], machines, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        Assert.Equal("editing checkout", Assert.Single(linked.LiveStrip).Preview.FallbackText);

        var twoLanes = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now.AddSeconds(-4)), FromHeartbeat = true, Reachable = true,
                EngineStatus = "editing checkout", WorktreeBranch = "T00-claude-2",
                Lanes = [new("T00-claude-1", "working"), new("T00-claude-2", "working")]
            }
        };
        var scoped = BuildOnOwnPcs(new(
            Project(), [], twoLanes, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        Assert.DoesNotContain("editing checkout", Assert.Single(scoped.LiveStrip, b => b.LaneId == "T00-claude-1").Preview.FallbackText);
        Assert.Equal("editing checkout", Assert.Single(scoped.LiveStrip, b => b.LaneId == "T00-claude-2").Preview.FallbackText);
    }

    [Fact]
    public void BoardMarkupKeepsOneGitHubReasonAndReachableStripTiles()
    {
        var razor = RepositorySource.Read("src/KanbanFlow/Components/Shared/FleetBoardDashboard.razor");
        var css = RepositorySource.Read("src/KanbanFlow/Components/Shared/FleetBoardDashboard.razor.css");
        var js = RepositorySource.Read("src/KanbanFlow/wwwroot/js/fleet-board.js");
        var guide = RepositorySource.Read("docs/USER-GUIDE.md");
        Assert.Contains("GitHub status unavailable:", razor, StringComparison.Ordinal);
        Assert.Contains("Runner isn't reporting its card. See setup", razor, StringComparison.Ordinal);
        Assert.DoesNotContain("PR status unavailable", razor, StringComparison.Ordinal);
        Assert.Contains(".age + .pr", css, StringComparison.Ordinal);
        Assert.Contains(".tile.building .meta", css, StringComparison.Ordinal);
        Assert.Contains("flex-wrap: wrap", css, StringComparison.Ordinal);
        Assert.Contains(".live-row", css, StringComparison.Ordinal);
        Assert.Contains("flex-wrap: nowrap", css, StringComparison.Ordinal);
        Assert.Contains("overflow-x: auto", css, StringComparison.Ordinal);
        Assert.Contains(".live .caption { flex: 0 0 auto;", css, StringComparison.Ordinal);
        Assert.Contains("height: 200px", css, StringComparison.Ordinal);
        Assert.Contains("height: 112px", css, StringComparison.Ordinal);
        Assert.Contains("scrollbar-color: #3a3a46 #121218", css, StringComparison.Ordinal);
        Assert.Contains("scrollbar-color: #3a3a46 #17171c", css, StringComparison.Ordinal);
        Assert.Contains("::-webkit-scrollbar", css, StringComparison.Ordinal);
        Assert.Contains("scrollbar-gutter: stable", css, StringComparison.Ordinal);
        Assert.Contains(".preview ::deep pre", css, StringComparison.Ordinal);
        Assert.Contains("white-space: pre-wrap", css, StringComparison.Ordinal);
        Assert.Contains("overflow-wrap: break-word", css, StringComparison.Ordinal);
        Assert.Contains("overflow: visible", css, StringComparison.Ordinal);
        Assert.Contains(".long-token", css, StringComparison.Ordinal);
        Assert.Contains("white-space: nowrap; overflow-wrap: normal", css, StringComparison.Ordinal);
        Assert.Contains("word-break: normal", css, StringComparison.Ordinal);
        Assert.Contains("justify-content: center", css, StringComparison.Ordinal);
        Assert.Contains("align-self: stretch", css, StringComparison.Ordinal);
        Assert.Contains("min-width: 100%", css, StringComparison.Ordinal);
        Assert.Contains("org.scrollWidth > org.clientWidth + 1", js, StringComparison.Ordinal);
        Assert.Contains("repeat(3, minmax(0, 1fr))", css, StringComparison.Ordinal);
        Assert.Contains("org-panel", razor, StringComparison.Ordinal);
        Assert.Contains("position: sticky", css, StringComparison.Ordinal);
        Assert.Contains("flex: 0 0 200px", css, StringComparison.Ordinal);
        Assert.Contains("fitOrg", js, StringComparison.Ordinal);
        Assert.Contains("fitOrg(root, null, true)", js, StringComparison.Ordinal);
        Assert.Contains("orgView && orgFitPending", razor, StringComparison.Ordinal);
        Assert.Contains("orgFitPending = true", razor, StringComparison.Ordinal);
        Assert.Contains("FitOrgWidthAsync", razor, StringComparison.Ordinal);
        Assert.Contains("NudgeOrgZoomAsync", razor, StringComparison.Ordinal);
        Assert.Contains("fleet-org-fit", razor, StringComparison.Ordinal);
        Assert.Contains("OrgWorkMarkup(work)", razor, StringComparison.Ordinal);
        Assert.Contains("Card unknown", razor, StringComparison.Ordinal);
        Assert.DoesNotContain("overflow-wrap: anywhere; word-break: break-word", css, StringComparison.Ordinal);
        Assert.Contains("GITHUB_TOKEN", guide, StringComparison.Ordinal);
        Assert.Contains("scrollStrip", js, StringComparison.Ordinal);
        Assert.Contains("cardId", guide, StringComparison.Ordinal);
        Assert.Contains("worktreeBranch", guide, StringComparison.Ordinal);
        Assert.Contains("POST /api/fleet/assign", guide, StringComparison.Ordinal);
        Assert.Contains("mode` `claim", guide, StringComparison.Ordinal);
        Assert.Contains("POST /api/fleet/work-preview", guide, StringComparison.Ordinal);
        Assert.Contains("Link to card", razor, StringComparison.Ordinal);
        Assert.Contains("Link to card", guide, StringComparison.Ordinal);
        Assert.Contains("stacked lane chips", guide, StringComparison.Ordinal);
        Assert.Contains(".tile.tall", css, StringComparison.Ordinal);
        Assert.Contains("data-flip-id=\"@(bot.Key)-work\"", razor, StringComparison.Ordinal);
        Assert.Contains("class=\"board-chrome\"", razor, StringComparison.Ordinal);
        Assert.Contains(".board-chrome", css, StringComparison.Ordinal);
        var chrome = razor.IndexOf("class=\"board-chrome\"", StringComparison.Ordinal);
        var banner = razor.IndexOf("data-testid=\"fleet-github-status\"", StringComparison.Ordinal);
        var shell = razor.IndexOf("class=\"shell\"", StringComparison.Ordinal);
        Assert.True(chrome >= 0 && banner > chrome && shell > banner);
    }

    [Fact]
    public void UnlinkedRunningLaneWithAPullRequestDrawsALinkableTile()
    {
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                ClaudeRuns = 1,
                WorktreeBranch = "cursor/paylocity-7473",
                Lanes = [new("T00-claude-1", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:T00FJLE", "T00-claude-1", null, "terminal",
            "PR #7473 · cursor/paylocity-7473", "working on payroll export", null, null, false, Now,
            "pc:T00FJLE/T00-claude-1");
        var model = FleetBoardComposer.Build(new FleetBoardInput(
            Project(), [], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now)
        {
            MachineProjects = new Dictionary<string, int> { ["T00FJLE"] = 10 }
        });

        Assert.Equal(model.WorkingHere.Count, model.WorkingCount);
        Assert.Equal(1, model.WorkingCount);
        Assert.Equal(0, model.IdleCount);
        var tile = Assert.Single(Column(model, FleetBoardColumn.Building).Tiles);
        Assert.Null(tile.TaskId);
        Assert.True(tile.CanLink);
        Assert.Equal("PR #7473 · cursor/paylocity-7473", tile.Title);
        Assert.Equal("working on payroll export", tile.Preview.FallbackText);
        Assert.DoesNotContain(Column(model, FleetBoardColumn.Building).Tiles, t => t.Title == "Working · card unknown");
        var bot = Assert.Single(model.LiveStrip);
        Assert.Equal("PR #7473 · cursor/paylocity-7473", bot.StatusLine);
    }

    [Fact]
    public void SharedCardKeepsOneTileStackedChipsAndBothLanePreviews()
    {
        var task = Task(1901, "Shared payroll card", WorkStatus.InProgress, "T00FJLE · Claude · T00-claude-2", Now);
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                ClaudeRuns = 1, CodexRuns = 1,
                Lanes = [new("claude-2", "working"), new("codex-7", "working")]
            }
        };
        var previews = new[]
        {
            new FleetWorkPreviewView(1, "pc:T00FJLE", "claude-2", 1901, "terminal",
                "claude preview", "claude tail", null, null, false, Now, "pc:T00FJLE/claude-2"),
            new FleetWorkPreviewView(2, "pc:T00FJLE", "codex-7", 1901, "terminal",
                "codex preview", "codex tail", null, null, false, Now, "pc:T00FJLE/codex-7")
        };
        var model = BuildOnOwnPcs(new(
            Project(), [task], machines, [], previews,
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        Assert.Equal(model.WorkingHere.Count, model.WorkingCount);
        Assert.Equal(2, model.WorkingCount);
        Assert.Equal(0, model.IdleCount);
        Assert.Equal(2, model.LiveStrip.Count);
        var tile = Assert.Single(Column(model, FleetBoardColumn.Building).Tiles, t => t.TaskId == 1901);
        Assert.Equal(2, tile.Chips?.Count);
        Assert.Contains(tile.Chips!, c => c.Label == "claude-2");
        Assert.Contains(tile.Chips!, c => c.Label == "codex-7");
        Assert.Equal(2, tile.Previews?.Count);
        Assert.Contains(tile.Previews!, p => p.FallbackText == "claude tail");
        Assert.Contains(tile.Previews!, p => p.FallbackText == "codex tail");
        Assert.DoesNotContain(Column(model, FleetBoardColumn.Building).Tiles, t => t.TaskId is null);

        var host = Assert.Single(model.Org.Computers, p => p.Name == "T00FJLE");
        Assert.Equal(1901, Assert.Single(host.Bots, b => b.LaneId == "claude-2").TaskId);
        Assert.Equal(1901, Assert.Single(host.Bots, b => b.LaneId == "codex-7").TaskId);
        Assert.Equal("claude tail", Assert.Single(host.Bots, b => b.LaneId == "claude-2").Preview.FallbackText);
        Assert.Equal("codex tail", Assert.Single(host.Bots, b => b.LaneId == "codex-7").Preview.FallbackText);
        Assert.Equal(tile, FleetBoardComposer.TileForBot(model.Columns.SelectMany(c => c.Tiles),
            Assert.Single(host.Bots, b => b.LaneId == "claude-2")));
        Assert.Equal(tile, FleetBoardComposer.TileForBot(model.Columns.SelectMany(c => c.Tiles),
            Assert.Single(host.Bots, b => b.LaneId == "codex-7")));
    }

    [Fact]
    public void CurrentAssignmentBeatsAnOlderPreviewCard()
    {
        var older = Task(2101, "Previous lane card", WorkStatus.InProgress, "Dell · Claude · lane-a", Now.AddHours(-2));
        var newer = Task(2102, "Current lane card", WorkStatus.InProgress, "Dell · Claude · lane-a", Now);
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("lane-a", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:Dell", "lane-a", 2101, "terminal",
            "old card preview", "old tail", null, null, false, Now.AddHours(-2), "pc:Dell/lane-a");
        var model = BuildOnOwnPcs(new(
            Project(), [older, newer], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        var bot = Assert.Single(model.LiveStrip, b => b.LaneId == "lane-a");
        Assert.Equal(2102, bot.TaskId);
        var tile = Assert.Single(Column(model, FleetBoardColumn.Building).Tiles, t => t.TaskId == 2102);
        Assert.Equal(2102, tile.TaskId);
        Assert.DoesNotContain(Column(model, FleetBoardColumn.Building).Tiles, t => t.TaskId == 2101);
    }

    [Fact]
    public void SharedCardAcrossTwoPcsKeepsOneTileAndBothMachines()
    {
        var task = Task(2201, "Cross-PC card", WorkStatus.InProgress, "Dell · Claude · lane-a", Now);
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("lane-a", "working")]
            },
            new("Acer", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("lane-b", "working")]
            }
        };
        var previews = new[]
        {
            new FleetWorkPreviewView(1, "pc:Dell", "lane-a", 2201, "terminal",
                "dell preview", "dell tail", null, null, false, Now, "pc:Dell/lane-a"),
            new FleetWorkPreviewView(2, "pc:Acer", "lane-b", 2201, "terminal",
                "acer preview", "acer tail", null, null, false, Now, "pc:Acer/lane-b")
        };
        var model = BuildOnOwnPcs(new(
            Project(), [task], machines, [], previews,
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        var tile = Assert.Single(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 2201);
        Assert.Equal(FleetBoardColumn.Building, tile.Column);
        Assert.Contains(tile.Chips!, c => c.Label == "lane-a");
        Assert.Contains(tile.Chips!, c => c.Label == "lane-b");
        Assert.Contains(tile.MachineIds!, id => id.Contains("Dell", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tile.MachineIds!, id => id.Contains("Acer", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Dell", tile.MachineName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Acer", tile.MachineName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Dell", tile.StatusLine, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Acer", tile.StatusLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Column(model, FleetBoardColumn.Building).Tiles, t => t.TaskId is null);
        Assert.Equal(2201, Assert.Single(model.LiveStrip, b => b.LaneId == "lane-b").TaskId);
        Assert.Equal(tile, FleetBoardComposer.TileForBot(model.Columns.SelectMany(c => c.Tiles),
            Assert.Single(model.LiveStrip, b => b.LaneId == "lane-b")));
    }

    [Fact]
    public void HeartbeatOrPreviewCardTextLinksAProjectCardWhenNothingCurrentExists()
    {
        var card = Task(3449, "Paylocity card", WorkStatus.Todo);
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                EngineStatus = "codex running · card #3449",
                WorktreeBranch = "codex-6",
                Lanes = [new("codex-6", "working"), new("codex-7", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:T00FJLE", "codex-7", null, "terminal",
            "working PR 7439 · card #3449", "card #3449 payroll", null, null, false, Now, "pc:T00FJLE/codex-7");
        var model = BuildOnOwnPcs(new(
            Project(), [card], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        Assert.Equal(3449, Assert.Single(model.LiveStrip, b => b.LaneId == "codex-6").TaskId);
        Assert.Equal(3449, Assert.Single(model.LiveStrip, b => b.LaneId == "codex-7").TaskId);
        var tile = Assert.Single(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 3449);
        Assert.Equal(FleetBoardColumn.Building, tile.Column);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.StatusLine.Contains("no card linked", StringComparison.Ordinal));

        var missing = BuildOnOwnPcs(new(
            Project(), [], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        Assert.All(missing.LiveStrip, bot => Assert.Null(bot.TaskId));

        var laterHeartbeat = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now.AddMinutes(1)), FromHeartbeat = true, Reachable = true,
                EngineStatus = "editing checkout", WorktreeBranch = "T00-claude-1", CurrentCardId = 1901,
                Lanes = [new("T00-claude-1", "working"), new("codex-6", "working")]
            }
        };
        var olderPreview = new FleetWorkPreviewView(2, "pc:T00FJLE", "codex-6", null, "terminal",
            "card #3449", "card #3449", null, null, false, Now, "pc:T00FJLE/codex-6");
        var afterBeat = BuildOnOwnPcs(new(
            Project(), [card, Task(1901, "Heartbeat card", WorkStatus.InProgress, "T00FJLE · Claude · T00-claude-1", Now)],
            laterHeartbeat, [], [olderPreview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now.AddMinutes(1)));
        Assert.Equal(3449, Assert.Single(afterBeat.LiveStrip, b => b.LaneId == "codex-6").TaskId);
    }

    [Fact]
    public void NewerConflictingHeartbeatDropsATextOnlyPreviewCard()
    {
        var card = Task(3449, "Paylocity card", WorkStatus.Todo);
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now.AddMinutes(1)), FromHeartbeat = true, Reachable = true,
                EngineStatus = "codex running · card #9999",
                WorktreeBranch = "lane-a",
                CurrentCardId = 9999,
                Lanes = [new("lane-a", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(3, "pc:T00FJLE", "lane-a", null, "terminal",
            "card #3449", "card #3449", null, null, false, Now, "pc:T00FJLE/lane-a");
        var model = BuildOnOwnPcs(new(
            Project(), [card], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now.AddMinutes(1)));

        Assert.Null(Assert.Single(model.LiveStrip, b => b.LaneId == "lane-a").TaskId);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 3449 && t.Column == FleetBoardColumn.Building);
    }

    [Fact]
    public void CurrentAssignmentStillBeatsAParsedPreviewCard()
    {
        var assigned = Task(3501, "Assigned card", WorkStatus.InProgress, "T00FJLE · Codex · lane-a", Now);
        var parsed = Task(3449, "Parsed card", WorkStatus.Todo);
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("lane-a", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:T00FJLE", "lane-a", null, "terminal",
            "card #3449", "card #3449", null, null, false, Now.AddMinutes(-10), "pc:T00FJLE/lane-a");
        var model = BuildOnOwnPcs(new(
            Project(), [assigned, parsed], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        Assert.Equal(3501, Assert.Single(model.LiveStrip, b => b.LaneId == "lane-a").TaskId);
    }

    [Fact]
    public void LivePreviewFormatLinksTheNamedProjectCard()
    {
        const string previewText = "nightclaude7444d | claude | PR #7444 | fix/payroll-card | card #3552";
        var card = Task(3552, "Payroll card", WorkStatus.Review, updated: Now.AddDays(-30));
        var other = Task(7444, "Unrelated card", WorkStatus.Todo);
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("nightclaude7444d", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:T00FJLE", "nightclaude7444d", null, "terminal",
            previewText, previewText, null, null, false, Now, "pc:T00FJLE/nightclaude7444d");
        var model = FleetBoardComposer.Build(new(
            Project(), [card, other], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        Assert.Equal(3552, Assert.Single(model.LiveStrip, b => b.LaneId == "nightclaude7444d").TaskId);
        Assert.Equal(FleetBoardColumn.Review, ColumnOf(model, 3552));
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.Title == "Working · card unknown");
        Assert.Equal(3552, FleetBoardComposer.ParseCardNumber(previewText));
    }

    [Fact]
    public void PreviewLinksTheLastProjectCardWhenAnEarlierCardNumberIsMissing()
    {
        var card = Task(3594, "Live card", WorkStatus.InProgress);
        var machines = new TeamMachine[]
        {
            new("GamingPC", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("claude-1", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:GamingPC", "claude-1", null, "terminal",
            "earlier card #12 then card #3594",
            "nightclaude7444d | claude | PR #7444 | fix/live | card #12\ncard #3594",
            null, null, false, Now, "pc:GamingPC/claude-1");
        var model = FleetBoardComposer.Build(new(
            Project(), [card], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        Assert.Equal(3594, Assert.Single(model.LiveStrip).TaskId);
        Assert.Equal(FleetBoardColumn.Building, ColumnOf(model, 3594));
    }

    [Fact]
    public void NewerAssignmentThatIsNotCurrentDoesNotDropAPreviewCard()
    {
        // Finished after the preview, so it is newer but no longer the lane's work. The preview itself has to be from the
        // last 10 minutes, since an older one describes an earlier run.
        var stale = Task(3501, "Finished card", WorkStatus.Done, "StreamPC · Claude · claude-1", Now.AddMinutes(-2));
        var named = Task(3596, "Preview card", WorkStatus.Review, updated: Now.AddDays(-20));
        var machines = new TeamMachine[]
        {
            new("StreamPC", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                Lanes = [new("claude-1", "working")]
            }
        };
        var preview = new FleetWorkPreviewView(1, "pc:StreamPC", "claude-1", null, "terminal",
            "nightclaude7444d | claude | PR #7444 | fix/stream | card #3596",
            "nightclaude7444d | claude | PR #7444 | fix/stream | card #3596",
            null, null, false, Now.AddMinutes(-5), "pc:StreamPC/claude-1");
        var model = FleetBoardComposer.Build(new(
            Project(), [stale, named], machines, [], [preview],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));

        Assert.Equal(3596, Assert.Single(model.LiveStrip, b => b.LaneId == "claude-1").TaskId);
        Assert.DoesNotContain(model.Columns.SelectMany(c => c.Tiles), t => t.Title == "Working · card unknown");
    }

    [Fact]
    public void CodexLaneKeepsCodexWhenTheCardAssigneeSaysClaude()
    {
        var task = Task(3601, "Codex lane card", WorkStatus.InProgress, "T00FJLE · Claude · codex-6", Now);
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                ClaudeRuns = 6, CodexRuns = 1,
                Lanes = [new("codex-6", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [task], machines, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        var bot = Assert.Single(model.LiveStrip, b => b.LaneId == "codex-6");
        Assert.Equal("Codex", bot.Engine);
        Assert.Equal("codex", bot.EngineColor);
        var tile = Assert.Single(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 3601);
        Assert.Contains("Codex", tile.ChipLabel, StringComparison.Ordinal);
        Assert.DoesNotContain("Claude", tile.ChipLabel, StringComparison.Ordinal);
    }

    [Fact]
    public void CodexLeaseWinsOverClaudeOnlyProcessCounts()
    {
        var task = Task(3701, "Neutral lane card", WorkStatus.InProgress, "T00FJLE · Codex · lane-a", Now);
        var lease = new FleetTaskLeaseView(91, 3701, 10, "pc:T00FJLE", "lane-a", "Codex", 600,
            Now, Now, Now.AddMinutes(8));
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                ClaudeRuns = 6, CodexRuns = 0,
                Lanes = [new("lane-a", "working")]
            }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [task], machines, [lease], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        var bot = Assert.Single(model.LiveStrip, b => b.LaneId == "lane-a");
        Assert.Equal("Codex", bot.Engine);
        Assert.Equal("codex", bot.EngineColor);
        var tile = Assert.Single(model.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 3701);
        Assert.Contains("Codex", tile.ChipLabel, StringComparison.Ordinal);
        Assert.DoesNotContain("Claude", tile.ChipLabel, StringComparison.Ordinal);
    }

    [Fact]
    public void IdleAndOfflinePcsMuteTheActivityBar()
    {
        var machines = new TeamMachine[]
        {
            new("Dell", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                CpuPercent = 91, RamGb = 32, FreeGb = 2, DiskGb = 4
            },
            new("TDesk", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                CpuPercent = 88, RamGb = 16, FreeGb = 1, DiskGb = 3,
                Lanes = [new("lane-a", "working")]
            },
            new("Acer", false) { FromHeartbeat = true, CpuPercent = 70 }
        };
        var model = BuildOnOwnPcs(new(
            Project(), [], machines, [], [],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now));
        var dell = Assert.Single(model.Org.Computers, p => p.Name == "Dell");
        Assert.Equal(0, dell.Working);
        Assert.True(dell.ActivityMuted);
        Assert.Equal(0, dell.ActivityPercent);
        var desk = Assert.Single(model.Org.Computers, p => p.Name == "TDesk");
        Assert.True(desk.Working > 0);
        Assert.False(desk.ActivityMuted);
        Assert.True(desk.ActivityPercent > 0);
        var acer = Assert.Single(model.Org.Computers, p => p.Name == "Acer");
        Assert.True(acer.ActivityMuted);
        Assert.Equal(0, acer.ActivityPercent);
    }

    [Fact]
    public void EveryColumnCapsTheFirstScreenAndKeepsTheRealHeaderCount()
    {
        var tasks = Enumerable.Range(1, 20)
            .Select(i => Task(i, "Review " + i, WorkStatus.Review, updated: Now.AddDays(-1)))
            .Concat(Enumerable.Range(21, 20).Select(i => Task(i, "Ready " + i, WorkStatus.Todo)))
            .ToArray();
        var queue = Enumerable.Range(1, 20)
            .Select(i => new FleetWorkQueueItemView(i, 10, i, i, "owner", Now, null, null, null, "queued",
                null, null, null, null, "Review " + i, "review", "reviewer", null))
            .Concat(Enumerable.Range(21, 20)
                .Select(i => new FleetWorkQueueItemView(i, 10, i, i, "owner", Now, null, null, null, "queued",
                    null, null, null, null, "Ready " + i, "build", "dev", null)))
            .ToArray();
        var model = FleetBoardComposer.Build(Input(tasks, new Dictionary<int, IReadOnlyList<FleetBoardLink>>()) with { Dispatches = queue });
        foreach (var column in model.Columns.Where(c => c.TotalCount > 12))
        {
            Assert.Equal(12, FleetBoardComposer.DisplayTiles(column, expanded: false, searching: false).Count);
            Assert.Equal(column.TotalCount - 12, column.HiddenCount);
            Assert.Equal(column.TotalCount, column.Tiles.Count);
        }
        Assert.Equal(20, Column(model, FleetBoardColumn.Review).TotalCount);
        Assert.Equal(20, Column(model, FleetBoardColumn.Queued).TotalCount);
    }

    private static FleetBoardInput Project10Fixture()
    {
        var tasks = new List<TaskItem>();
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>>();

        for (var i = 1; i <= 5; i++)
            tasks.Add(Task(i, "Ready " + i, WorkStatus.Todo));

        var lanes = new[] { "T00-claude-1", "T00-claude-2", "T00-claude-3", "T00-claude-4", "T00-claude-5" };
        for (var i = 0; i < lanes.Length; i++)
        {
            var id = 1901 + i;
            tasks.Add(Task(id, "Live lane " + lanes[i], WorkStatus.InProgress,
                $"T00FJLE · Claude · {lanes[i]}", Now));
        }

        tasks.Add(Task(2001, "Recent review", WorkStatus.Review, updated: Now.AddDays(-1)));
        tasks.Add(Task(2002, "Open PR review", WorkStatus.Review, updated: Now.AddDays(-2)));
        links[2002] = [new("https://github.com/brew/topia/pull/21", "PR #21", "open", "pending")];
        tasks.Add(Task(2003, "Open PR building elsewhere", WorkStatus.InProgress, updated: Now.AddHours(-3)));
        links[2003] = [new("https://github.com/brew/topia/pull/22", "PR #22", "open", "pending")];
        tasks.Add(Task(2004, "Unknown PR review", WorkStatus.Review, updated: Now.AddHours(-6)));
        links[2004] = [new("https://github.com/brew/topia/pull/23", "PR #23", "unknown", null)];

        tasks.Add(Blocked(2101, "Blocked card"));
        tasks.Add(Task(2102, "Failed checks", WorkStatus.Review, updated: Now.AddHours(-2)));
        links[2102] = [new("https://github.com/brew/topia/pull/24", "PR #24", "open", "fail")];
        tasks.Add(Task(2103, "Quiet reservation", WorkStatus.InProgress, "T00FJLE · Claude · old-lane", Now.AddHours(-2)));
        tasks.Add(Task(2104, "Needs approval review", WorkStatus.Review, updated: Now.AddHours(-1)));

        for (var i = 0; i < 643; i++)
        {
            var id = 3000 + i;
            tasks.Add(Task(id, "Old review " + id, WorkStatus.Review, updated: Now.AddDays(-30)));
            links[id] = [new($"https://github.com/brew/topia/pull/{1000 + i}", $"PR #{1000 + i}", "unknown", null)];
        }

        for (var i = 0; i < 1390; i++)
        {
            var id = 5000 + i;
            tasks.Add(Task(id, "Old reserved " + id, WorkStatus.Todo, "T00FJLE · Claude · reserved", Now.AddDays(-12)));
        }

        for (var i = 1; i <= 17; i++)
        {
            var done = Task(i + 100, "Done " + i, WorkStatus.Done, updated: Now.AddHours(-2));
            done.CompletedAt = Now.AddHours(-2);
            tasks.Add(done);
        }
        tasks.Add(Task(2201, "Merged review", WorkStatus.Review, updated: Now.AddDays(-20)));
        links[2201] = [new("https://github.com/brew/topia/pull/9", "PR #9", "closed", "pass")];

        var roster = lanes.Select(name => new FleetLane(name, "working"))
            .Concat(Enumerable.Range(1, 9).Select(i => new FleetLane("T00-idle-" + i, "idle")))
            .ToArray();
        var machines = new TeamMachine[]
        {
            new("T00FJLE", true)
            {
                SampleAt = new DateTimeOffset(Now), FromHeartbeat = true, Reachable = true,
                ClaudeRuns = 5, CpuPercent = 41, RamGb = 64, FreeGb = 20, DiskGb = 30,
                CurrentCardId = 1901, WorktreeBranch = "T00-claude-1",
                Lanes = roster
            },
            new("Acer", false) { FromHeartbeat = true },
            new("GamingPC", false) { FromHeartbeat = true },
            new("StreamPC", false) { FromHeartbeat = true }
        };

        var readiness = new Dictionary<int, TaskReadinessResult>
        {
            [2104] = new(ReadinessPolicy.Off, false, false, true, 1, ["Waiting for Joel"], [], new PlanDriftResult(false, [], false, []))
        };

        return new(Project(), tasks, machines, [], [], links, [], readiness, Now);
    }

    private static FleetBoardColumnView Column(FleetBoardModel model, FleetBoardColumn column) =>
        model.Columns.Single(c => c.Column == column);

    private static FleetBoardColumn ColumnOf(FleetBoardModel model, int taskId) =>
        model.Columns.SelectMany(c => c.Tiles).Single(t => t.TaskId == taskId).Column;

    private static Project Project() => new() { Id = 10, Name = "BrewTopia", Description = "Run the factory." };

    private static TaskItem Task(
        int id, string name, WorkStatus status, string? assignee = null, DateTime? updated = null) => new()
    {
        Id = id,
        Name = name,
        Status = status,
        FeatureId = 1,
        Assignee = assignee,
        UpdatedAt = updated ?? Now,
        CreatedAt = updated ?? Now
    };

    private static TaskItem Blocked(int id, string name)
    {
        var task = Task(id, name, WorkStatus.InProgress, updated: Now.AddHours(-1));
        task.WorkerBlocked = true;
        return task;
    }

    /// <summary>Every PC works only for this project. A PC of no or several projects needs other evidence for its lanes.</summary>
    private static FleetBoardModel BuildOnOwnPcs(FleetBoardInput input) => FleetBoardComposer.Build(input with
    {
        MachineProjects = input.Machines.ToDictionary(m => m.Name, _ => input.Project.Id)
    });

    private static FleetBoardInput Input(
        IReadOnlyList<TaskItem> tasks,
        IReadOnlyDictionary<int, IReadOnlyList<FleetBoardLink>> links) =>
        new(Project(), tasks, [new TeamMachine("T00FJLE", true)
        {
            FromHeartbeat = true, Reachable = true, SampleAt = new DateTimeOffset(Now)
        }], [], [], links, [], null, Now);
}
