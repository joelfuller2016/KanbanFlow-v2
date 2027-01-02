using AngleSharp.Html.Parser;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests;

public sealed class FleetDashboardTests
{
    [Fact]
    public async Task FleetMapIsTheDefaultDashboard()
    {
        var project = new Project { Id = 10, Name = "BrewTopia" };
        using var factory = new SqliteFileTestFactory();
        await using var db = factory.CreateDbContext();
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        var html = await RenderAsync<FleetDashboard>(project, [], TeamSnapshot.Empty(10), layout: null, factory);
        Assert.Contains("aria-label=\"Fleet map\"", html);
        Assert.Contains("Classic layouts", html);
        Assert.DoesNotContain("data-layout=\"board\"", html);
    }

    [Fact]
    public async Task ClassicBoardRemainsAvailable()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 1, CodexRuns = 1, CurrentCardId = 1816
                }
            ]
        };
        var cards = new[]
        {
            new TaskItem { Id = 1816, Name = "Live heartbeat card", Status = WorkStatus.InProgress, FeatureId = 1, Assignee = "Dell · Codex · GP-codex-2" },
            new TaskItem { Id = 1817, Name = "Ready card", Status = WorkStatus.Todo, FeatureId = 1, Priority = TaskPriority.High }
        };
        var html = await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: "board");
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-dashboard'][data-layout='board']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-assign-work']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-org-toggle']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-column-queued']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-column-review']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-column-qa']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-column-deploy']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-needs-you-filter']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-queue-panel']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-tile-1817']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-pc-tiles']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-leds-pc:Dell']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-sidebar']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-goal']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-working-here']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-live-strip']"));
        Assert.Contains("BrewTopia · Factory", doc.QuerySelector("[data-testid='fleet-board-title']")!.TextContent);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-1816']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-column-building'] [data-testid='fleet-tile-1816']"));
    }

    [Fact]
    public async Task ReadyColumnKeepsOverflowCardsReachableFromTheBoard()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            FleetWorkQueueSchema.EnsureSchema(db);
            var projectRow = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Id = 1, ProjectId = 10, Name = "Ops" };
            db.AddRange(projectRow, feature);
            for (var i = 1; i <= 14; i++)
            {
                db.Tasks.Add(new TaskItem { Id = i, Name = "Ready " + i, Status = WorkStatus.Todo, FeatureId = 1 });
                db.FleetWorkQueueItems.Add(new FleetWorkQueueItem
                {
                    ProjectId = 10, TaskId = i, Position = i, QueuedBy = "owner",
                    Status = FleetWorkQueueStatuses.Queued, Stage = FleetWorkQueueStages.Build, Role = FleetWorkQueueRoles.Dev
                });
            }
            await db.SaveChangesAsync();
        }

        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var cards = Enumerable.Range(1, 14)
            .Select(i => new TaskItem { Id = i, Name = "Ready " + i, Status = WorkStatus.Todo, FeatureId = 1 })
            .ToArray();
        var html = await RenderAsync<FleetDashboard>(project, cards, TeamSnapshot.Empty(10), layout: "board", factory);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-1']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-12']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-tile-13']"));
        var more = doc.QuerySelector("[data-testid='fleet-column-more-queued']");
        Assert.NotNull(more);
        Assert.Equal("button", more!.TagName, ignoreCase: true);
        Assert.Contains("+2 more", more.TextContent);
        Assert.Equal("14", doc.QuerySelector("[data-testid='fleet-column-queued'] b")!.TextContent.Trim());
        var cardLink = doc.QuerySelector("[data-testid='fleet-card-link-1']");
        Assert.NotNull(cardLink);
        Assert.Equal("#1", cardLink!.TextContent.Trim());
        Assert.Equal("/project/10?view=fleet&task=1", cardLink.GetAttribute("href"));
        Assert.Contains("Queued #1", doc.QuerySelector("[data-testid='fleet-tile-1']")!.TextContent);
    }

    [Fact]
    public async Task QueuedReviewQaAndDeployTilesKeepRemove()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            FleetWorkQueueSchema.EnsureSchema(db);
            var projectRow = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Id = 1, ProjectId = 10, Name = "Ops" };
            db.AddRange(projectRow, feature);
            db.Tasks.AddRange(
                new TaskItem { Id = 21, Name = "Waiting review", Status = WorkStatus.Review, FeatureId = 1 },
                new TaskItem { Id = 22, Name = "Waiting QA", Status = WorkStatus.Review, FeatureId = 1 },
                new TaskItem { Id = 23, Name = "Waiting deploy", Status = WorkStatus.Review, FeatureId = 1 });
            db.FleetWorkQueueItems.AddRange(
                new FleetWorkQueueItem { ProjectId = 10, TaskId = 21, Position = 1, QueuedBy = "owner", Status = FleetWorkQueueStatuses.Queued, Stage = FleetWorkQueueStages.Review, Role = FleetWorkQueueRoles.Reviewer },
                new FleetWorkQueueItem { ProjectId = 10, TaskId = 22, Position = 2, QueuedBy = "owner", Status = FleetWorkQueueStatuses.Queued, Stage = FleetWorkQueueStages.Qa, Role = FleetWorkQueueRoles.Qa },
                new FleetWorkQueueItem { ProjectId = 10, TaskId = 23, Position = 3, QueuedBy = "owner", Status = FleetWorkQueueStatuses.Queued, Stage = FleetWorkQueueStages.Deploy, Role = FleetWorkQueueRoles.Deployer });
            await db.SaveChangesAsync();
        }

        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var cards = new[]
        {
            new TaskItem { Id = 21, Name = "Waiting review", Status = WorkStatus.Review, FeatureId = 1 },
            new TaskItem { Id = 22, Name = "Waiting QA", Status = WorkStatus.Review, FeatureId = 1 },
            new TaskItem { Id = 23, Name = "Waiting deploy", Status = WorkStatus.Review, FeatureId = 1 }
        };
        var html = await RenderAsync<FleetDashboard>(project, cards, TeamSnapshot.Empty(10), layout: "board", factory);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-queue-remove-21']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-queue-remove-22']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-queue-remove-23']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-queue-up-21']"));
    }

    [Fact]
    public async Task StatusChipFocusExpandsAColumnPastTheFirstTwelveTiles()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            FleetWorkQueueSchema.EnsureSchema(db);
            var projectRow = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Id = 1, ProjectId = 10, Name = "Ops" };
            db.AddRange(projectRow, feature);
            for (var i = 1; i <= 14; i++)
            {
                db.Tasks.Add(new TaskItem { Id = i, Name = "Ready " + i, Status = WorkStatus.Todo, FeatureId = 1 });
                db.FleetWorkQueueItems.Add(new FleetWorkQueueItem
                {
                    ProjectId = 10, TaskId = i, Position = i, QueuedBy = "owner",
                    Status = FleetWorkQueueStatuses.Queued, Stage = FleetWorkQueueStages.Build, Role = FleetWorkQueueRoles.Dev
                });
            }
            await db.SaveChangesAsync();
        }

        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var cards = Enumerable.Range(1, 14)
            .Select(i => new TaskItem { Id = i, Name = "Ready " + i, Status = WorkStatus.Todo, FeatureId = 1 })
            .ToArray();
        var html = await RenderAsync<FleetDashboard>(project, cards, TeamSnapshot.Empty(10), layout: "board", factory, focusCardId: 13);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-13']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-14']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-column-more-queued']"));
    }

    [Fact]
    public async Task SimplifiedFleetRemainsAvailable()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 1, CodexRuns = 1, CurrentCardId = 1816
                },
                new("Acer", false) { FromHeartbeat = true }
            ]
        };
        var cards = new[]
        {
            new TaskItem
            {
                Id = 1816, Name = "Live heartbeat card", Status = WorkStatus.InProgress, FeatureId = 1,
                Assignee = "Dell · Codex · GP-codex-2",
                Attachments =
                [
                    new() { SourceUrl = "https://github.com/brew/topia/pull/12", FileName = "PR" },
                    new() { SourceUrl = "https://github.com/brew/topia/issues/9", FileName = "Issue" }
                ]
            },
            new TaskItem { Id = 1817, Name = "Ready card", Status = WorkStatus.Todo, FeatureId = 1, Priority = TaskPriority.High }
        };
        var html = await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: "rack");
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-dashboard'][data-layout='simple']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-assign-work']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-more']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-pc-pc:Dell']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-leds-pc:Dell']"));
        Assert.Contains("Dell", doc.Body!.TextContent);
        Assert.DoesNotContain("Offline", doc.QuerySelector("[data-testid='fleet-pc-pc:Dell']")!.TextContent);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-ready-1817']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-ready-assign-1817']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-offline-summary']"));
        Assert.Contains("Acer", doc.QuerySelector("[data-testid='fleet-offline-summary']")!.TextContent);
        Assert.Null(doc.QuerySelector("[data-testid='fleet-step-1']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-registry']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-machine-table']"));
        Assert.Contains("Working", doc.Body.TextContent);
        Assert.Contains("#1816", doc.Body.TextContent);
        Assert.Contains(doc.QuerySelectorAll("[data-testid='fleet-work-card-1816'] a"),
            a => a.GetAttribute("href") == "https://github.com/brew/topia/pull/12");
        Assert.Contains(doc.QuerySelectorAll("[data-testid='fleet-work-card-1816'] a"),
            a => a.GetAttribute("href") == "https://github.com/brew/topia/issues/9");
        Assert.Contains("PR #12", doc.Body.TextContent);
        Assert.Contains("#9", doc.Body.TextContent);
    }

    [Fact]
    public async Task GuidedFleetRemainsAvailableBehindTheLayoutFlag()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var html = await RenderAsync<FleetDashboard>(project, [], TeamSnapshot.Empty(10), layout: "guided");
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-step-1']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-compact-toggle']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-registry']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-machine-table']"));
    }

    [Fact]
    public async Task HealthyLongRunningLeaseStaysWorkingWhenHeartbeatsAreFresh()
    {
        using var factory = new SqliteFileTestFactory();
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Id = 1, Name = "Ops", Project = project };
            var task = new TaskItem { Id = 1816, Name = "Long run", Status = WorkStatus.InProgress, Feature = feature };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            taskId = task.Id;
            var now = DateTime.UtcNow;
            db.FleetTaskLeases.Add(new FleetTaskLease
            {
                TaskId = taskId,
                MachineId = "pc:Dell",
                LaneId = "De-codex-1",
                Provider = "Codex",
                TtlSeconds = 600,
                AcquiredAt = now.AddMinutes(-12),
                HeartbeatAt = now,
                ExpiresAt = now.AddMinutes(8)
            });
            await db.SaveChangesAsync();
        }

        var projectView = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 0, CodexRuns = 1, CurrentCardId = 1816
                }
            ]
        };
        var cards = new[]
        {
            new TaskItem { Id = 1816, Name = "Long run", Status = WorkStatus.InProgress, FeatureId = 1, Assignee = "Dell · Codex · De-codex-1" }
        };
        var html = await RenderAsync<FleetDashboard>(projectView, cards, snapshot, layout: "rack", factory);
        var doc = new HtmlParser().ParseDocument(html);
        var card = doc.QuerySelector("[data-testid='fleet-work-card-1816']");
        Assert.NotNull(card);
        Assert.Contains("Working", card!.TextContent);
        Assert.DoesNotContain("Stale", card.TextContent);
        Assert.Contains("12m", card.TextContent);
    }

    [Fact]
    public async Task BoardFetchesPullStatusOnlyForPipelineCardsAndRunningLanes()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 1, CodexRuns = 1, CurrentCardId = 1816,
                    Lanes = [new("De-codex-1", "working"), new("De-claude-1", "working")]
                }
            ]
        };
        var cards = new[]
        {
            new TaskItem
            {
                Id = 1816, Name = "Live heartbeat card", Status = WorkStatus.InProgress, FeatureId = 1,
                Attachments = [new() { SourceUrl = "https://github.com/brew/topia/pull/12", FileName = "PR" }]
            },
            new TaskItem
            {
                Id = 1817, Name = "Running lane card", Status = WorkStatus.Review, FeatureId = 1,
                Assignee = "Dell · Claude · De-claude-1", UpdatedAt = DateTime.UtcNow,
                Attachments = [new() { SourceUrl = "https://github.com/brew/topia/pull/13", FileName = "PR" }]
            },
            new TaskItem
            {
                Id = 1818, Name = "Old review card", Status = WorkStatus.Review, FeatureId = 1,
                UpdatedAt = DateTime.UtcNow.AddDays(-40),
                Attachments = [new() { SourceUrl = "https://github.com/brew/topia/pull/99", FileName = "PR" }]
            }
        };
        var github = new FakeGitHubClient
        {
            PullJson = """{"number":12,"title":"PR","html_url":"https://github.com/brew/topia/pull/12","draft":false,"state":"open","head":{"ref":"feat/12","sha":"abc123"},"user":{"login":"joel"}}"""
        };

        await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: "board", github: github);
        for (var i = 0; i < 40 && github.RequestedUrls.Count == 0; i++)
            await Task.Delay(25);

        Assert.Contains(github.RequestedUrls, url => url.Contains("/pulls/12", StringComparison.Ordinal));
        Assert.Contains(github.RequestedUrls, url => url.Contains("/pulls/13", StringComparison.Ordinal));
        Assert.DoesNotContain(github.RequestedUrls, url => url.Contains("/pulls/99", StringComparison.Ordinal));
        Assert.DoesNotContain(github.RequestedUrls, url => url.Contains("/pulls?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IncompleteGitHubCacheDoesNotMarkAnAbsentPullRequestClosed()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 0, CodexRuns = 1, CurrentCardId = 1816
                }
            ]
        };
        var cards = new[]
        {
            new TaskItem
            {
                Id = 1816, Name = "Live heartbeat card", Status = WorkStatus.InProgress, FeatureId = 1,
                Attachments = [new() { SourceUrl = "https://github.com/brew/topia/pull/12", FileName = "PR" }]
            }
        };

        var failed = await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: "rack",
            github: new FakeGitHubClient { Fail = true });
        var failedDoc = new HtmlParser().ParseDocument(failed);
        Assert.Contains("unknown", failedDoc.QuerySelector("[data-testid='fleet-work-card-1816']")!.TextContent);
        Assert.DoesNotContain("closed", failedDoc.QuerySelector("[data-testid='fleet-work-card-1816']")!.TextContent);

        var complete = await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: "rack",
            github: new FakeGitHubClient
            {
                PullJson = """{"number":12,"title":"PR 12","html_url":"https://github.com/brew/topia/pull/12","draft":false,"state":"closed","head":{"ref":"feat/12","sha":"abc123"},"user":{"login":"joel"}}"""
            });
        var completeDoc = new HtmlParser().ParseDocument(complete);
        Assert.Contains("closed", completeDoc.QuerySelector("[data-testid='fleet-work-card-1816']")!.TextContent);
    }

    [Fact]
    public async Task WorkPreviewImageUrlsIncludeACaptureRevision()
    {
        using var factory = new SqliteFileTestFactory();
        var captured = new DateTime(2026, 12, 28, 3, 0, 0, DateTimeKind.Utc);
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Id = 1, Name = "Ops", Project = project };
            var task = new TaskItem { Id = 1816, Name = "Preview card", Status = WorkStatus.InProgress, Feature = feature };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            db.FleetTaskLeases.Add(new FleetTaskLease
            {
                TaskId = 1816,
                MachineId = "pc:Dell",
                LaneId = "De-codex-1",
                Provider = "Codex",
                TtlSeconds = 600,
                AcquiredAt = now,
                HeartbeatAt = now,
                ExpiresAt = now.AddMinutes(8)
            });
            db.FleetWorkPreviews.Add(new FleetWorkPreview
            {
                MachineId = "pc:Dell",
                LaneId = "De-codex-1",
                TaskId = 1816,
                Kind = "screenshot",
                SummaryText = "live",
                ContentType = "image/png",
                ImageBytes = [1, 2, 3],
                CapturedAt = captured,
                UpdatedAt = captured
            });
            await db.SaveChangesAsync();
        }

        var projectView = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 0, CodexRuns = 1, CurrentCardId = 1816
                }
            ]
        };
        var cards = new[]
        {
            new TaskItem { Id = 1816, Name = "Preview card", Status = WorkStatus.InProgress, FeatureId = 1, Assignee = "Dell · Codex · De-codex-1" }
        };
        var html = await RenderAsync<FleetDashboard>(projectView, cards, snapshot, layout: "rack", factory);
        var doc = new HtmlParser().ParseDocument(html);
        var image = doc.QuerySelector("[data-testid='fleet-work-card-1816'] img");
        Assert.NotNull(image);
        var src = image!.GetAttribute("src");
        Assert.Contains("/api/fleet/work-preview/", src);
        Assert.Contains("?v=" + new DateTimeOffset(captured).ToUnixTimeMilliseconds(), src);
    }

    [Fact]
    public async Task ExpiredLeaseKeepsTheClaimedCardVisibleWithReassignAndUnassign()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Id = 1, Name = "Ops", Project = project };
            var task = new TaskItem
            {
                Id = 1816, Name = "Reserved card", Status = WorkStatus.Todo, Feature = feature,
                Assignee = "Dell · Codex · De-codex-1", ClaimedBy = "Dell · Codex · De-codex-1",
                ClaimedAt = DateTime.UtcNow.AddMinutes(-5)
            };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            var expired = DateTime.UtcNow.AddMinutes(-3);
            db.FleetTaskLeases.Add(new FleetTaskLease
            {
                TaskId = 1816,
                MachineId = "pc:Dell",
                LaneId = "De-codex-1",
                Provider = "Codex",
                TtlSeconds = 120,
                AcquiredAt = expired.AddMinutes(-2),
                HeartbeatAt = expired,
                ExpiresAt = expired
            });
            await db.SaveChangesAsync();
        }

        var projectView = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 0, CodexRuns = 0
                }
            ]
        };
        var cards = new[]
        {
            new TaskItem
            {
                Id = 1816, Name = "Reserved card", Status = WorkStatus.Todo, FeatureId = 1,
                Assignee = "Dell · Codex · De-codex-1", ClaimedBy = "Dell · Codex · De-codex-1",
                ClaimedAt = DateTime.UtcNow.AddMinutes(-5)
            }
        };
        var html = await RenderAsync<FleetDashboard>(projectView, cards, snapshot, layout: "rack", factory);
        var doc = new HtmlParser().ParseDocument(html);
        var card = doc.QuerySelector("[data-testid='fleet-work-card-1816']");
        Assert.NotNull(card);
        Assert.Contains("Waiting", card!.TextContent);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-reassign-1816']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-unassign-1816']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-ready-1816']"));
        Assert.Contains("lease expired", doc.QuerySelector("[data-testid='fleet-attention']")!.TextContent);
    }

    [Fact]
    public async Task WorkerBlockedTaskIsCountedOnceInTheBlockedTotal()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Id = 1, Name = "Ops", Project = project };
            var task = new TaskItem
            {
                Id = 1816, Name = "Blocked card", Status = WorkStatus.InProgress, Feature = feature,
                WorkerBlocked = true, Assignee = "Dell · Codex · De-codex-1"
            };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            db.FleetTaskLeases.Add(new FleetTaskLease
            {
                TaskId = 1816,
                MachineId = "pc:Dell",
                LaneId = "De-codex-1",
                Provider = "Codex",
                TtlSeconds = 600,
                AcquiredAt = now,
                HeartbeatAt = now,
                ExpiresAt = now.AddMinutes(8)
            });
            await db.SaveChangesAsync();
        }

        var projectView = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 0, CodexRuns = 1, CurrentCardId = 1816
                }
            ]
        };
        var cards = new[]
        {
            new TaskItem
            {
                Id = 1816, Name = "Blocked card", Status = WorkStatus.InProgress, FeatureId = 1,
                WorkerBlocked = true, Assignee = "Dell · Codex · De-codex-1"
            }
        };
        var html = await RenderAsync<FleetDashboard>(projectView, cards, snapshot, layout: "rack", factory);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.Equal("Blocked 1", doc.QuerySelector("[data-testid='fleet-count-blocked']")!.TextContent.Trim());
        Assert.Contains("Blocked", doc.QuerySelector("[data-testid='fleet-work-card-1816']")!.TextContent);
    }

    [Fact]
    public async Task TwoLeasesOnTheSameLaneRenderWithoutDuplicateKeyErrors()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Id = 1, Name = "Ops", Project = project };
            var first = new TaskItem { Id = 11, Name = "First lane card", Status = WorkStatus.InProgress, Feature = feature, Assignee = "Dell · Codex · De-codex-1" };
            var second = new TaskItem { Id = 12, Name = "Second lane card", Status = WorkStatus.InProgress, Feature = feature, Assignee = "Dell · Codex · De-codex-1" };
            db.AddRange(project, feature, first, second);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            db.FleetTaskLeases.AddRange(
                new FleetTaskLease
                {
                    TaskId = 11, MachineId = "pc:Dell", LaneId = "De-codex-1", Provider = "Codex",
                    TtlSeconds = 600, AcquiredAt = now, HeartbeatAt = now, ExpiresAt = now.AddMinutes(8)
                },
                new FleetTaskLease
                {
                    TaskId = 12, MachineId = "pc:Dell", LaneId = "De-codex-1", Provider = "Codex",
                    TtlSeconds = 600, AcquiredAt = now, HeartbeatAt = now, ExpiresAt = now.AddMinutes(8)
                });
            await db.SaveChangesAsync();
        }

        var projectView = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    ClaudeRuns = 0, CodexRuns = 1
                }
            ]
        };
        var cards = new[]
        {
            new TaskItem { Id = 11, Name = "First lane card", Status = WorkStatus.InProgress, FeatureId = 1, Assignee = "Dell · Codex · De-codex-1" },
            new TaskItem { Id = 12, Name = "Second lane card", Status = WorkStatus.InProgress, FeatureId = 1, Assignee = "Dell · Codex · De-codex-1" }
        };
        var html = await RenderAsync<FleetDashboard>(projectView, cards, snapshot, layout: "board", factory);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-dashboard'][data-layout='board']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-sidebar-bot-pc:Dell/De-codex-1']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-sidebar-bot-pc:Dell/De-codex-1/12']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-live-pc:Dell/De-codex-1']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-live-pc:Dell/De-codex-1/12']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-11']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-12']"));
    }

    [Fact]
    public async Task SidebarMemoryKeepsFullNotesAndOffersShowAll()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off };
            db.Add(project);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            for (var i = 1; i <= 5; i++)
            {
                db.FleetProjectMemoryNotes.Add(new FleetProjectMemoryNote
                {
                    ProjectId = 10,
                    Title = $"Note {i} title. Extra title sentence.",
                    Content = $"Full body {i}. Second sentence stays available.",
                    Author = "Joel",
                    CreatedAt = now.AddMinutes(i),
                    UpdatedAt = now.AddMinutes(i)
                });
            }
            await db.SaveChangesAsync();
        }

        var projectView = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var html = await RenderAsync<FleetDashboard>(projectView, [], TeamSnapshot.Empty(10), layout: "board", factory);
        var doc = new HtmlParser().ParseDocument(html);
        var memory = doc.QuerySelector("[data-testid='fleet-memory']");
        Assert.NotNull(memory);
        Assert.Equal(4, memory!.QuerySelectorAll("[data-testid^='fleet-memory-note-']").Length);
        Assert.Contains("Note 5 title.", memory.TextContent);
        Assert.DoesNotContain("Note 1 title.", memory.TextContent);
        Assert.DoesNotContain("Second sentence stays available.", memory.TextContent);
        var more = doc.QuerySelector("[data-testid='fleet-memory-more']");
        Assert.NotNull(more);
        Assert.Contains("Show all (5)", more!.TextContent);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-memory-toggle-5']"));
    }

    [Fact]
    public async Task CompactFleetIsAvailableWhenTheLayoutFlagIsSet()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("GamingPC", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, CpuPercent = 33, FreeGb = 12.4, FromHeartbeat = true,
                    CurrentCardId = 1839, Lanes = [new("lane-1", "working")]
                }
            ],
            Attention = ["Dell is offline"]
        };
        var cards = new[] { new TaskItem { Id = 1839, Name = "Heartbeat ingestion", Status = WorkStatus.InProgress, FeatureId = 1 } };
        var html = await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: "compact");
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-machine-table']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-registry']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-attention']"));
        Assert.Contains("Needs attention", doc.Body!.TextContent);
        Assert.Contains("GamingPC", doc.Body.TextContent);
        Assert.Contains("33%", doc.Body.TextContent);
        Assert.Contains("12.4 GiB", doc.Body.TextContent);
        Assert.Contains("#1839", doc.Body.TextContent);
        Assert.Contains("Online", doc.Body.TextContent);
        Assert.Null(doc.QuerySelector("[data-testid='fleet-step-1']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-card-1839']"));
    }

    private static async Task<string> RenderAsync<T>(
        Project project, TaskItem[] cards, TeamSnapshot snapshot, string? layout,
        SqliteFileTestFactory? existingFactory = null, IGitHubReadClient? github = null, int? focusCardId = null) where T : IComponent
    {
        var uri = layout switch
        {
            "board" => "http://localhost/project/10?view=fleet&fleetLayout=board",
            "compact" => "http://localhost/project/10?view=fleet&fleetLayout=compact",
            "guided" => "http://localhost/project/10?view=fleet&fleetLayout=guided",
            "rack" => "http://localhost/project/10?view=fleet&fleetLayout=rack",
            "simple" => "http://localhost/project/10?view=fleet&fleetLayout=simple",
            _ => "http://localhost/project/10?view=fleet"
        };
        var nav = new TestNavigationManager(uri);
        using var ownedFactory = existingFactory == null ? new SqliteFileTestFactory() : null;
        var factory = existingFactory ?? ownedFactory!;
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        var services = new ServiceCollection().AddLogging()
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .AddSingleton<NavigationManager>(nav)
            .AddSingleton(new FleetWorkerOptions())
            .AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<FleetHeartbeatStore>()
            .AddScoped<FleetAssignmentStore>()
            .AddScoped<FleetLeaseStore>()
            .AddSingleton<AzureVmDiscovery>()
            .AddSingleton<FleetLiveComposer>()
            .AddScoped<FleetLiveService>()
            .AddScoped<FleetPhaseEventStore>()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddScoped<NeedsYouService>()
            .AddSingleton<FleetStuckCache>()
            .AddScoped<FleetWorkPreviewStore>()
            .AddScoped<ITaskService, TaskService>()
            .AddSingleton(new TaskAttachmentStorage(attachments))
            .AddScoped<ITaskResourceService, TaskResourceService>()
            .AddScoped<FleetAssignService>()
            .AddScoped<FleetWorkQueueStore>()
            .AddScoped<FleetWorkQueueService>()
            .AddScoped<FleetHandoffStore>()
            .AddScoped<FleetCardEventStore>()
            .AddScoped<FleetHandoffPipelineService>()
            .AddScoped<FleetProjectMemoryStore>()
            .AddSingleton<IJSRuntime, NullJsRuntime>();
        if (github != null)
        {
            services.AddSingleton<IGitHubReadClient>(github);
            services.AddSingleton<IGitHubRepoAllowlist>(GitHubRepoAllowlist.AllowAll);
            services.AddSingleton<GitHubReadCache>();
        }
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        RenderFragment child = b =>
        {
            b.OpenComponent<T>(0);
            b.AddAttribute(1, "Project", project);
            b.AddAttribute(2, "Tasks", cards);
            if (focusCardId is int focus)
                b.AddAttribute(3, "FocusCardId", focus);
            b.CloseComponent();
        };
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<CascadingValue<TeamMapState>>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Value"] = TeamMapState.Next(null, snapshot),
                    ["ChildContent"] = child
                }));
            return result.ToHtmlString();
        });
    }

    [Theory]
    [InlineData("?view=fleet")]
    [InlineData("?view=fleet&lane=CX&machine=Desk&fleetLayout=board")]
    public void LayoutToggleReplacesDrawerHistoryEvenWhenNavigationUriLooksClean(string query)
    {
        var navigation = new TestNavigationManager("http://localhost/project/10" + query);
        FleetDashboard.NormalizeLayoutUrl(navigation);
        Assert.Equal("http://localhost/project/10?view=fleet", navigation.Replacement);
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager(string uri) => Initialize("http://localhost/", uri);
        public string? Replacement { get; private set; }
        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            if (options.ReplaceHistoryEntry) Replacement = uri;
        }
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    internal sealed class NullJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;
    }

    private sealed class FakeGitHubClient : IGitHubReadClient
    {
        public bool Fail { get; set; }
        public string PullsJson { get; set; } = "[]";
        public string? PullJson { get; set; }
        public List<string> RequestedUrls { get; } = [];

        public Task<string?> ResolveCredentialAsync(CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<string> GetAsync(string url, string? credential, CancellationToken ct)
        {
            RequestedUrls.Add(url);
            if (Fail) throw new HttpRequestException("GitHub is unavailable.");
            if (url.Contains("/pulls?", StringComparison.Ordinal)) return Task.FromResult(PullsJson);
            if (PullJson is not null && url.Contains("/pulls/", StringComparison.Ordinal) && !url.Contains("/files", StringComparison.Ordinal))
                return Task.FromResult(PullJson);
            if (url.Contains("/check-runs", StringComparison.Ordinal))
                return Task.FromResult("""{"check_runs":[]}""");
            return Task.FromResult("[]");
        }
    }
}
