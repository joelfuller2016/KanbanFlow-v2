using AngleSharp.Html.Parser;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests;

public sealed class FleetDashboardTests
{
    [Fact]
    public async Task BoardFleetIsTheDefaultDashboard()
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
        var html = await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: null);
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
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-working-here'] [data-testid^='fleet-lane-row-']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-lanes']"));
        Assert.DoesNotContain("Running lanes", doc.Body!.TextContent);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-board-columns']"));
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
        var html = await RenderAsync<FleetDashboard>(project, cards, TeamSnapshot.Empty(10), layout: null, factory);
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
        var html = await RenderAsync<FleetDashboard>(project, cards, TeamSnapshot.Empty(10), layout: null, factory);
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
        var html = await RenderAsync<FleetDashboard>(project, cards, TeamSnapshot.Empty(10), layout: null, factory, focusCardId: 13);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-13']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-14']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-column-more-queued']"));
    }

    [Fact]
    public async Task SimplifiedFleetIsTheDefaultDashboard()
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

        await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: null, github: github);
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
                // Output from before the lease would be an earlier run's.
                AcquiredAt = captured.AddMinutes(-1),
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
        Assert.Contains("?v=1816-", src);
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
        var html = await RenderAsync<FleetDashboard>(projectView, cards, snapshot, layout: null, factory);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-dashboard'][data-layout='board']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-sidebar-bot-pc:Dell/De-codex-1']"));
        // Only the newest lease on the slot runs. The other card keeps its tile.
        Assert.Null(doc.QuerySelector("[data-testid='fleet-sidebar-bot-pc:Dell/De-codex-1/12']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-live-pc:Dell/De-codex-1']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-live-pc:Dell/De-codex-1/12']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-11']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-tile-12']"));
    }

    [Fact]
    public async Task BoardDrawsOneRowPerStoredLaneReport()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature
            {
                Id = 1, Name = "Ops", Project = new Project { Id = 10, Name = "BrewTopia" },
                Tasks = [new TaskItem { Id = 3449, Name = "Shared card" }]
            });
            FleetWorkPreview Lane(string slot, string lane, string engine, int pull, int? card) => new()
            {
                MachineId = "pc:T00FJLE", LaneId = slot, TaskId = card, Kind = "terminal",
                SummaryText = $"{lane} PR #{pull}", CapturedAt = DateTime.UtcNow,
                TerminalTail = $"{lane} | {engine} | PR #{pull} | fix/x | {(card is int id ? $"card #{id}" : "no linked card")}"
            };
            db.FleetWorkPreviews.AddRange(
                Lane("codex-5", "nightfix7439d", "claude", 7439, 3449),
                Lane("codex-7", "nightrev7443d", "codex", 7443, 3449),
                Lane("claude-1", "nightfix7473c", "claude", 7473, null),
                new FleetWorkPreview
                {
                    MachineId = "pc:T00FJLE", LaneId = "claude-9", Kind = "terminal", SummaryText = "p51 gsdfix PR #12",
                    TerminalTail = "gsdfix | project 51 | claude | PR #12 | fix/gsd | no linked card", CapturedAt = DateTime.UtcNow
                });
            db.Projects.Add(new Project { Id = 51, Name = "GSD" });
            await db.SaveChangesAsync();
        }
        // T00FJLE serves only project 10, which places its lane that names no card and no project.
        var assignments = new FleetAssignmentStore(factory);
        await assignments.RegisterMachinesAsync([("pc:T00FJLE", "T00FJLE")]);
        await assignments.UpsertAsync(new("pc:T00FJLE", 10));

        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("T00FJLE", true) { SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, ClaudeRuns = 2, CodexRuns = 1 },
                new("Acer", false) { FromHeartbeat = true }
            ]
        };
        var cards = new[] { new TaskItem { Id = 3449, Name = "Shared card", Status = WorkStatus.InProgress, FeatureId = 1 } };
        var doc = new HtmlParser().ParseDocument(
            await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: null, factory));

        string Row(string slot) => doc.QuerySelector($"[data-testid='fleet-lane-row-pc:T00FJLE/{slot}']")!.TextContent;
        Assert.Contains("nightfix7439d", Row("codex-5"));
        Assert.Contains("Claude", Row("codex-5"));
        Assert.Contains("PR #7439", Row("codex-5"));
        Assert.Contains("#3449", Row("codex-5"));
        Assert.Contains("shared card", Row("codex-5"));
        Assert.Contains("Codex", Row("codex-7"));
        Assert.Contains("shared card", Row("codex-7"));
        Assert.Contains("No card", Row("claude-1"));
        Assert.DoesNotContain("shared card", Row("claude-1"));
        Assert.Contains("Acer (offline)", doc.QuerySelector("[data-testid='fleet-lanes-idle']")!.TextContent);
        Assert.DoesNotContain("gsdfix", doc.Body!.TextContent);

        var gsd = new Project { Id = 51, Name = "GSD" };
        var other = new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(
            gsd, [], snapshot with { ProjectId = 51 }, layout: null, factory));
        Assert.Contains("gsdfix", other.QuerySelector("[data-testid='fleet-lane-row-pc:T00FJLE/claude-9']")!.TextContent);
        Assert.Single(other.QuerySelectorAll("[data-testid^='fleet-lane-row-']"));
        Assert.DoesNotContain("7439", other.Body!.TextContent);
        Assert.DoesNotContain("7473", other.Body!.TextContent);

        // The rack draws claude-1 and codex-n from process counts, so it must not attach project 10 output to them.
        var rack = await RenderAsync<FleetDashboard>(gsd, [], snapshot with { ProjectId = 51 }, layout: "rack", factory);
        Assert.DoesNotContain("nightfix7473c", rack);
        Assert.Contains("nightfix7473c", await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: "rack", factory));
    }

    [Fact]
    public async Task TheRackLeavesOutWorkOfAnotherProject()
    {
        using var factory = new SqliteFileTestFactory();
        var now = DateTime.UtcNow;
        TaskItem Work(int id) => new() { Id = id, Name = "Work " + id, Status = WorkStatus.InProgress, UpdatedAt = now };
        await using (var db = factory.CreateDbContext())
        {
            FleetTaskLease Lease(int card, string slot) => new()
            {
                TaskId = card, MachineId = "pc:Demo", LaneId = slot, Provider = "Codex", TtlSeconds = 600,
                AcquiredAt = now.AddMinutes(-2), HeartbeatAt = now, ExpiresAt = now.AddSeconds(55)
            };
            db.Add(new Feature { Id = 1, Name = "A", Project = new Project { Id = 37, Name = "First" }, Tasks = [Work(311)] });
            db.Add(new Feature { Id = 2, Name = "B", Project = new Project { Id = 84, Name = "Second" }, Tasks = [Work(333), Work(344)] });
            db.AddRange(Lease(311, "codex-1"), Lease(333, "foreign-lane"));
            db.FleetWorkPreviews.Add(new FleetWorkPreview
            {
                MachineId = "pc:Demo", LaneId = "codex-3", Kind = "terminal", TaskId = 344, CapturedAt = now,
                TerminalTail = "gamma | codex | PR #9 | fix/x | card #344"
            });
            await db.SaveChangesAsync();
        }
        // Two leased lanes, one reporting lane and a heartbeat for it account for all three processes.
        var snapshot = TeamSnapshot.Empty(37) with
        {
            Machines = [new("Demo", true) { SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, CodexRuns = 3, CurrentCardId = 344, WorktreeBranch = "codex-3" }]
        };

        async Task<AngleSharp.Html.Dom.IHtmlDocument> Rack(int id, params int[] cards) => new HtmlParser().ParseDocument(
            await RenderAsync<FleetDashboard>(new Project { Id = id, Name = "P" + id }, cards.Select(Work).ToArray(),
                snapshot with { ProjectId = id }, layout: "rack", factory));
        static string[] Cards(AngleSharp.Html.Dom.IHtmlDocument doc) =>
            doc.QuerySelectorAll("[data-testid^='fleet-work-card-']").Select(e => e.GetAttribute("data-testid")!["fleet-work-card-".Length..]).Order().ToArray();

        var first = await Rack(37, 311);
        Assert.Equal(["311"], Cards(first));
        Assert.Contains("Working 1", first.QuerySelector("[data-testid='fleet-count-working']")!.TextContent);
        var attention = first.QuerySelector("[data-testid='fleet-attention']")!.TextContent;
        Assert.Contains("Lease on #311 is stalling", attention);
        Assert.DoesNotContain("333", first.Body!.TextContent);
        Assert.DoesNotContain("foreign-lane", first.Body!.TextContent);
        Assert.DoesNotContain("gamma", first.Body!.TextContent);

        var second = await Rack(84, 333, 344);
        Assert.Equal(["333", "344"], Cards(second));
        Assert.Contains("Lease on #333 is stalling", second.QuerySelector("[data-testid='fleet-attention']")!.TextContent);
        Assert.DoesNotContain("311", second.Body!.TextContent);

        // A project with no work on this PC has no lit lanes either.
        var idle = await Rack(99);
        Assert.Empty(Cards(idle));
        Assert.Empty(idle.QuerySelectorAll(".led.green"));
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
        var html = await RenderAsync<FleetDashboard>(projectView, [], TeamSnapshot.Empty(10), layout: null, factory);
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

    /// <summary>Card 311 belongs to project 37 and card 322 to project 84. The PC "Demo" is enabled for the given projects.</summary>
    private static async Task<Func<int, string?, Task<AngleSharp.Html.Dom.IHtmlDocument>>> TwoProjectPcAsync(
        SqliteFileTestFactory factory, TeamMachine machine, int[] enabled, params object[] rows)
    {
        TaskItem Work(int id) => new() { Id = id, Name = "Work " + id, Status = WorkStatus.InProgress, UpdatedAt = DateTime.UtcNow };
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Id = 1, Name = "A", Project = new Project { Id = 37, Name = "First" }, Tasks = [Work(311)] });
            db.Add(new Feature { Id = 2, Name = "B", Project = new Project { Id = 84, Name = "Second" }, Tasks = [Work(322)] });
            await db.SaveChangesAsync();
            db.AddRange(rows);
            await db.SaveChangesAsync();
        }
        var assignments = new FleetAssignmentStore(factory);
        await assignments.RegisterMachinesAsync([("pc:Demo", "Demo")]);
        foreach (var project in enabled) await assignments.UpsertAsync(new("pc:Demo", project));
        return async (id, layout) => new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(
            new Project { Id = id, Name = "P" + id }, [Work(id == 37 ? 311 : 322)],
            TeamSnapshot.Empty(id) with { Machines = [machine] }, layout, factory));
    }

    private static FleetTaskLease DemoLease(int card, string slot, int minutesAgo, int secondsLeft = 480) => new()
    {
        TaskId = card, MachineId = "pc:Demo", LaneId = slot, Provider = "Codex", TtlSeconds = 600,
        AcquiredAt = DateTime.UtcNow.AddMinutes(-minutesAgo), HeartbeatAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddSeconds(secondsLeft)
    };

    private static TeamMachine Demo() => new("Demo", true) { SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true };

    private static string TextOf(AngleSharp.Html.Dom.IHtmlDocument doc, string id) =>
        doc.QuerySelector($"[data-testid='{id}']")?.TextContent.Trim() ?? "";

    [Fact]
    public async Task TheRackDrawsALeaseAndAnotherSlotsHeartbeatOnOneCardAsTwoWorkers()
    {
        using var factory = new SqliteFileTestFactory();
        var render = await TwoProjectPcAsync(factory, Demo() with { CurrentCardId = 311, WorktreeBranch = "codex-2" }, [37, 84],
            DemoLease(311, "codex-1", 5));
        var rack = await render(37, "rack");
        Assert.Equal("Working 2", TextOf(rack, "fleet-count-working"));
        Assert.Equal(2, rack.QuerySelectorAll("[data-testid='fleet-work-card-311']").Length);
        Assert.Equal("Working 0", TextOf(await render(84, "rack"), "fleet-count-working"));
    }

    [Fact]
    public async Task TheRackDrawsAPlainPreviewOnTheProjectOfItsCard()
    {
        using var factory = new SqliteFileTestFactory();
        // The PC is enabled only for the other project.
        var render = await TwoProjectPcAsync(factory, Demo() with { CodexRuns = 1 }, [37], new FleetWorkPreview
        {
            MachineId = "pc:Demo", LaneId = "codex-1", Kind = "terminal", CapturedAt = DateTime.UtcNow, TerminalTail = "card #322 marker"
        });
        var owner = await render(84, "rack");
        Assert.Equal("Working 1", TextOf(owner, "fleet-count-working"));
        Assert.Contains("marker", TextOf(owner, "fleet-work-card-322"));
        var other = await render(37, "rack");
        Assert.Equal("Working 0", TextOf(other, "fleet-count-working"));
        Assert.Equal("Online · 0 working", TextOf(other, "fleet-pc-status-pc:Demo"));
        Assert.DoesNotContain("marker", other.Body!.TextContent);
    }

    [Fact]
    public async Task TheRackDoesNotWarnAboutALeaseThatLostItsSlot()
    {
        using var factory = new SqliteFileTestFactory();
        var render = await TwoProjectPcAsync(factory, Demo() with { CodexRuns = 1 }, [37, 84],
            DemoLease(311, "codex-1", 4, secondsLeft: 50), DemoLease(322, "codex-1", 2, secondsLeft: 50));
        var old = await render(37, "rack");
        Assert.Equal("Working 0", TextOf(old, "fleet-count-working"));
        Assert.DoesNotContain("stalling", TextOf(old, "fleet-attention"));
        Assert.Contains("Lease on #322 is stalling", TextOf(await render(84, "rack"), "fleet-attention"));
    }

    [Fact]
    public async Task ThePcLineLeavesOutProcessesOfAnotherProject()
    {
        using var factory = new SqliteFileTestFactory();
        var render = await TwoProjectPcAsync(factory, Demo() with { CodexRuns = 1, CurrentCardId = 322, WorktreeBranch = "codex-1" }, [37, 84],
            DemoLease(322, "codex-1", 5));
        Assert.Equal("No reported lanes: Demo", TextOf(await render(37, null), "fleet-lanes-idle"));
        Assert.Contains("#322", TextOf(await render(84, null), "fleet-lane-row-pc:Demo/codex-1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCompactTableShowsOnlyThisProjectsCard(bool leased)
    {
        using var factory = new SqliteFileTestFactory();
        var render = await TwoProjectPcAsync(factory, Demo() with { CodexRuns = 1, CurrentCardId = 322, WorktreeBranch = "codex-1" }, [37, 84],
            leased ? [DemoLease(322, "codex-1", 5)] : []);
        var other = await render(37, "compact");
        Assert.NotNull(other.QuerySelector("[data-testid='fleet-machine-pc:Demo']"));
        Assert.DoesNotContain("322", other.Body!.TextContent);
        Assert.Contains("0 working", other.QuerySelector(".sub")!.TextContent);
        var owner = await render(84, "compact");
        Assert.Equal("#322 · Work 322", TextOf(owner, "fleet-current-card-322"));
        Assert.Contains("1 working", owner.QuerySelector(".sub")!.TextContent);
    }

    [Fact]
    public async Task TheRackShowsEachSlotsOwnTextOnASharedCard()
    {
        using var factory = new SqliteFileTestFactory();
        var render = await TwoProjectPcAsync(factory,
            Demo() with { CodexRuns = 2, CurrentCardId = 311, WorktreeBranch = "codex-2", EngineStatus = "second-slot-status" }, [37, 84],
            DemoLease(311, "codex-1", 5), new FleetWorkPreview
            {
                MachineId = "pc:Demo", LaneId = "codex-1", TaskId = 311, Kind = "terminal", CapturedAt = DateTime.UtcNow, TerminalTail = "first-slot-terminal"
            });
        var cards = (await render(37, "rack")).QuerySelectorAll("[data-testid='fleet-work-card-311'] .preview").Select(e => e.TextContent).ToArray();
        Assert.Equal(2, cards.Length);
        Assert.Single(cards, text => text.Contains("first-slot-terminal"));
        Assert.Single(cards, text => text.Contains("second-slot-status"));
    }

    [Theory]
    [InlineData(null, "article.live")]
    [InlineData("rack", "[data-testid='fleet-work-card-311']")]
    public async Task TwoPcsOnOneCardAndSlotNameShowTheirOwnText(string? layout, string selector)
    {
        using var factory = new SqliteFileTestFactory();
        TaskItem Work() => new() { Id = 311, Name = "Work 311", Status = WorkStatus.InProgress, UpdatedAt = DateTime.UtcNow };
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = new Project { Id = 37, Name = "First" }, Tasks = [Work()] });
            await db.SaveChangesAsync();
            db.Add(new FleetWorkPreview
            {
                MachineId = "pc:Demo", LaneId = "codex-1", TaskId = 311, Kind = "terminal", CapturedAt = DateTime.UtcNow, TerminalTail = "demo-only-terminal"
            });
            await db.SaveChangesAsync();
        }
        var demo = Demo() with { CodexRuns = 1, CurrentCardId = 311, WorktreeBranch = "codex-1", EngineStatus = "demo-status" };
        var html = await RenderAsync<FleetDashboard>(new Project { Id = 37, Name = "First" }, [Work()],
            TeamSnapshot.Empty(37) with { Machines = [demo, demo with { Name = "Desk", EngineStatus = "desk-status" }] }, layout, factory);
        var texts = new HtmlParser().ParseDocument(html).QuerySelectorAll(selector).Select(e => e.TextContent).ToArray();
        Assert.Equal(2, texts.Length);
        Assert.Contains("demo-only-terminal", Assert.Single(texts, t => t.Contains("Demo")));
        var desk = Assert.Single(texts, t => t.Contains("Desk"));
        Assert.Contains("desk-status", desk);
        Assert.DoesNotContain("demo-only-terminal", desk);
    }

    [Fact]
    public async Task TheBranchTooltipRepairsBrokenPunctuation()
    {
        using var factory = new SqliteFileTestFactory();
        var render = await TwoProjectPcAsync(factory, Demo(), [37], new FleetWorkPreview
        {
            MachineId = "pc:Demo", LaneId = "codex-1", Kind = "terminal", CapturedAt = DateTime.UtcNow,
            TerminalTail = "alpha | codex | PR #5 | fix/AΓÇôH | no linked card\noutput"
        });
        var board = await render(37, null);
        Assert.NotNull(board.QuerySelector("[data-testid='fleet-lane-row-pc:Demo/codex-1'] [title='fix/A–H']"));
        Assert.DoesNotContain("ΓÇô", board.DocumentElement.OuterHtml);
    }

    [Fact]
    public async Task TheCompactHeaderCountsWorkersOfEveryPc()
    {
        using var factory = new SqliteFileTestFactory();
        TaskItem[] cards = [.. new[] { 311, 344 }.Select(id => new TaskItem { Id = id, Name = "Work " + id, Status = WorkStatus.InProgress, UpdatedAt = DateTime.UtcNow })];
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature
            {
                Name = "A", Project = new Project { Id = 37, Name = "First" },
                Tasks = [.. cards.Select(c => new TaskItem { Id = c.Id, Name = c.Name, Status = c.Status })]
            });
            await db.SaveChangesAsync();
        }
        async Task<string> Header(string ticketPc) => new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(
            new Project { Id = 37, Name = "First" }, cards, TeamSnapshot.Empty(37) with
            {
                Machines = [Demo() with { CodexRuns = 1, CurrentCardId = 311, WorktreeBranch = "codex-1" }, new("Desk", true) { SampleAt = DateTimeOffset.UtcNow }],
                Tickets = new Dictionary<int, TeamTicketInfo> { [344] = new(344, Pc: ticketPc, Recent: true) }
            }, "compact", factory)).QuerySelector(".sub")!.TextContent;
        Assert.Contains("2 working", await Header("Desk"));
        // On the same PC the ticket can be the lane's own.
        Assert.Contains("1 working", await Header("Demo"));
    }

    [Fact]
    public async Task ATicketOnANameThatAPcAndAVmShareCountsForNeither()
    {
        TaskItem[] cards = [new() { Id = 344, Name = "Work 344", Status = WorkStatus.InProgress, UpdatedAt = DateTime.UtcNow }];
        async Task<AngleSharp.Html.Dom.IHtmlDocument> Compact(params TeamMachine[] machines) => new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(
            new Project { Id = 37, Name = "First" }, cards, TeamSnapshot.Empty(37) with
            {
                Machines = machines, Tickets = new Dictionary<int, TeamTicketInfo> { [344] = new(344, Pc: "Desk", Recent: true) }
            }, "compact"));
        var pc = new TeamMachine("Desk", true) { SampleAt = DateTimeOffset.UtcNow };
        var alone = await Compact(pc);
        Assert.Contains("1 working", alone.QuerySelector(".sub")!.TextContent);
        Assert.Single(alone.QuerySelectorAll("[data-testid='fleet-current-card-344']"));
        var shared = await Compact(pc, new TeamMachine("Desk", null) { IsVm = true, Power = "running" });
        Assert.Contains("0 working", shared.QuerySelector(".sub")!.TextContent);
        Assert.Empty(shared.QuerySelectorAll("[data-testid='fleet-current-card-344']"));
    }

    [Theory]
    [InlineData("slot-archived", -86400, false)]
    [InlineData("slot-archived", -20, false)]
    [InlineData("slot-A", -20, true)]
    public async Task R17_TheRackShowsNoOutputOfAnotherSlot(string slot, int seconds, bool shown)
    {
        using var factory = new SqliteFileTestFactory();
        var render = await TwoProjectPcAsync(factory, Demo(), [37], DemoLease(311, "slot-A", 1), new FleetWorkPreview
        {
            MachineId = "pc:Demo", LaneId = slot, TaskId = 311, TaskIdSent = true, Kind = "terminal", CapturedAt = DateTime.UtcNow.AddSeconds(seconds),
            TaskIdAt = DateTime.UtcNow.AddSeconds(seconds), TerminalTail = "output-marker"
        });
        var tile = (await render(37, "rack")).QuerySelectorAll("[data-testid='fleet-work-card-311']").First(e => e.TextContent.Contains("slot-A"));
        Assert.Equal(shown, tile.TextContent.Contains("output-marker"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R21_TheRackKeepsTheReservationOfAnOlderLease(bool overtaken)
    {
        using var factory = new SqliteFileTestFactory();
        TaskItem Work(int id) => new() { Id = id, Name = "Work " + id, Status = WorkStatus.InProgress, UpdatedAt = DateTime.UtcNow };
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = new Project { Id = 37, Name = "First" }, Tasks = [Work(311), Work(322)] });
            db.Add(DemoLease(311, "codex-1", 4));
            if (overtaken) db.Add(DemoLease(322, "codex-1", 1));
            await db.SaveChangesAsync();
        }
        var rack = new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(new Project { Id = 37, Name = "First" }, [Work(311), Work(322)],
            TeamSnapshot.Empty(37) with { Machines = [Demo() with { CodexRuns = 1, CurrentCardId = overtaken ? 322 : 311, WorktreeBranch = "codex-1", EngineStatus = "live-marker" }] }, "rack", factory));
        Assert.Equal("Working 1", TextOf(rack, "fleet-count-working"));
        var older = Assert.Single(rack.QuerySelectorAll("[data-testid='fleet-work-card-311']"));
        Assert.NotNull(older.QuerySelector("[data-testid='fleet-reassign-311']"));
        Assert.Equal(!overtaken, older.TextContent.Contains("live-marker"));
        Assert.Equal(overtaken, older.TextContent.Contains("Reserved"));
        Assert.Equal(overtaken ? 1 : 0, rack.QuerySelectorAll("[data-testid='fleet-work-card-322']").Length);
    }

    /// <summary>Two live leases on slot A of the PC "Demo", 311 and the newer 322, in the given layout.</summary>
    private static async Task<AngleSharp.Html.Dom.IHtmlDocument> TwoLeasesOnOneSlotAsync(SqliteFileTestFactory factory, bool online, bool alsoOnB, string? layout = "rack")
    {
        TaskItem Work(int id) => new() { Id = id, Name = "Work " + id, Status = WorkStatus.InProgress, UpdatedAt = DateTime.UtcNow };
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = new Project { Id = 37, Name = "First" }, Tasks = [Work(311), Work(322)] });
            db.AddRange(DemoLease(311, "slot-A", 4), DemoLease(322, "slot-A", 1));
            if (alsoOnB)
                db.Add(new FleetWorkPreview
                {
                    MachineId = "pc:Demo", LaneId = "slot-B", TaskId = 311, TaskIdSent = true, TaskIdAt = DateTime.UtcNow, Kind = "terminal", CapturedAt = DateTime.UtcNow,
                    SummaryText = "p37 beta PR #7", TerminalTail = "beta | project 37 | codex | PR #7 | fix/b | card #311\nmarker-B"
                });
            await db.SaveChangesAsync();
        }
        return new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(new Project { Id = 37, Name = "First" }, [Work(311), Work(322)],
            TeamSnapshot.Empty(37) with { Machines = [online ? Demo() : new("Demo", false) { SampleAt = DateTimeOffset.UtcNow.AddMinutes(-20) }] }, layout, factory));
    }

    [Theory]
    [InlineData(false, "Online · 1 of 1 working", 1)]
    [InlineData(true, "Online · 2 of 2 working", 2)]
    public async Task G20_ARackReservationAddsNoSlotAndKeepsItsOwnActions(bool alsoOnB, string heading, int lights)
    {
        using var factory = new SqliteFileTestFactory();
        var rack = await TwoLeasesOnOneSlotAsync(factory, online: true, alsoOnB);
        Assert.Equal(heading, TextOf(rack, "fleet-pc-status-pc:Demo"));
        Assert.Equal(lights, rack.QuerySelectorAll("[data-testid='fleet-leds-pc:Demo'] .led").Length);
        var reserved = Assert.Single(rack.QuerySelectorAll("[data-testid='fleet-work-card-311'][data-lane='slot-A']"));
        Assert.Contains("Reserved — slot-A runs other work", reserved.TextContent);
        Assert.DoesNotContain("marker-B", reserved.TextContent);
        Assert.NotNull(reserved.QuerySelector("[data-testid='fleet-reassign-311']"));
        var working = rack.QuerySelectorAll("[data-testid='fleet-work-card-311'][data-lane='slot-B']");
        Assert.Equal(alsoOnB ? 1 : 0, working.Length);
        Assert.All(working, w => Assert.Contains("marker-B", w.TextContent));
    }

    [Fact]
    public async Task G20_AReservationOnAnOfflinePcCanStillBeMoved()
    {
        using var factory = new SqliteFileTestFactory();
        var rack = await TwoLeasesOnOneSlotAsync(factory, online: false, alsoOnB: false);
        Assert.Null(rack.QuerySelector("[data-testid='fleet-leds-pc:Demo']"));
        var reserved = Assert.Single(rack.QuerySelectorAll("[data-testid='fleet-attention'] [data-testid='fleet-work-card-311']"));
        Assert.Contains("Reserved — slot-A runs other work", reserved.TextContent);
        Assert.NotNull(reserved.QuerySelector("[data-testid='fleet-reassign-311']"));
        Assert.Equal("Working 0", TextOf(rack, "fleet-count-working"));
    }

    [Theory]
    [InlineData("pc:Demo", true)]
    [InlineData("pc:Demo", false)]
    [InlineData("vm:Demo", true)]
    [InlineData("vm:Demo", false)]
    public async Task Review12_A10_OfflineReservationKeepsItsTypedMachine(string machineId, bool listed)
    {
        using var factory = new SqliteFileTestFactory();
        var project = new Project { Id = 37, Name = "First" };
        TaskItem[] cards = [new() { Id = 311, Name = "First card" }, new() { Id = 322, Name = "Second card" }];
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = project, Tasks = [.. cards] });
            foreach (var lease in new[] { DemoLease(311, "slot-A", 4), DemoLease(322, "slot-A", 1) })
            {
                lease.MachineId = machineId;
                db.Add(lease);
            }
            await db.SaveChangesAsync();
        }
        var snapshot = TeamSnapshot.Empty(37) with
        {
            Machines = listed ? [new("Demo", false) { IsVm = machineId == "vm:Demo", SampleAt = DateTimeOffset.UtcNow.AddMinutes(-20) }] : []
        };
        var rack = new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(project, cards, snapshot, "rack", factory));
        var card = Assert.Single(rack.QuerySelectorAll("[data-testid='fleet-work-card-311']"));
        Assert.NotNull(card.QuerySelector("[data-testid='fleet-reassign-311']"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("rack")]
    public async Task Review12_B04_HeartbeatOnAnotherProjectsCardConsumesNoStatusReads(string? layout)
    {
        using var factory = new SqliteFileTestFactory();
        var project = new Project { Id = 37, Name = "Local" };
        var local = new TaskItem { Id = 311, Name = "Local work", Status = WorkStatus.InProgress };
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "Local feature", Project = project, Tasks = [local] });
            db.Add(new Feature { Name = "Foreign feature", Project = new Project { Id = 49, Name = "Elsewhere" },
                Tasks = [new TaskItem { Id = 322, Name = "Foreign work", Status = WorkStatus.InProgress }] });
            await db.SaveChangesAsync();
            db.Add(new FleetTaskHandoff { TaskId = 322, AgentName = "reporter", Summary = "handoff", PrUrl = "https://github.com/acme/other/pull/7" });
            db.Add(new TaskAttachment { TaskItemId = 322, FileName = "PR", SourceUrl = "https://github.com/acme/other/pull/8" });
            await db.SaveChangesAsync();
        }
        var snapshot = TeamSnapshot.Empty(37) with
        {
            Machines = [new("Desk", true) { FromHeartbeat = true, SampleAt = DateTimeOffset.UtcNow, WorktreeBranch = "slot-B", CurrentCardId = 322 }]
        };
        var github = new FakeGitHubClient();
        await RenderAsync<FleetDashboard>(project, [local], snapshot, layout, factory, github);
        Assert.Empty(github.RequestedUrls);
    }

    [Theory]
    [InlineData(null, 4, false)]
    [InlineData("rack", 4, false)]
    [InlineData(null, 0, true)]
    [InlineData("rack", 0, true)]
    public async Task G25_OnlyRunningLanesAndPipelineCardsAskGitHub(string? layout, int minutesOld, bool asks)
    {
        using var factory = new SqliteFileTestFactory();
        const string pull = "https://github.com/acme/quiet/pull/7";
        TaskItem Work() => new() { Id = 311, Name = "Work 311", Status = WorkStatus.InProgress, FeatureId = 8, UpdatedAt = DateTime.UtcNow };
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Id = 8, Name = "A", Project = new Project { Id = 37, Name = "First" }, Tasks = [Work()] });
            await db.SaveChangesAsync();
            db.Add(new TaskAttachment { TaskItemId = 311, FileName = "PR", SourceUrl = pull });
            var captured = DateTime.UtcNow.AddMinutes(-minutesOld);
            db.Add(new FleetWorkPreview
            {
                MachineId = "pc:Demo", LaneId = "slot-A", TaskId = 311, TaskIdSent = true, TaskIdAt = captured, Kind = "terminal", CapturedAt = captured, UpdatedAt = captured,
                SummaryText = "p37 alpha PR #7", TerminalTail = "alpha | project 37 | codex | PR #7 | fix/a | card #311"
            });
            await db.SaveChangesAsync();
        }
        var github = new FakeGitHubClient
        {
            PullJson = """{"number":7,"title":"PR","html_url":"https://github.com/acme/quiet/pull/7","draft":false,"state":"open","head":{"ref":"fix/a","sha":"abc123"},"user":{"login":"x"}}"""
        };
        async Task<AngleSharp.Html.Dom.IHtmlDocument> Render() => new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(
            new Project { Id = 37, Name = "First" }, [Work()], TeamSnapshot.Empty(37) with { Machines = [Demo()] }, layout, factory, github));
        var page = await Render();
        Assert.Equal(asks, github.RequestedUrls.Any(url => url.Contains("/pulls/7", StringComparison.Ordinal)));
        // The late row still links its pull request, from what is stored here, and warns about nothing.
        if (layout is null) Assert.NotNull(page.QuerySelector($"[data-testid='fleet-lane-row-pc:Demo/slot-A'] a[href='{pull}']"));
        Assert.DoesNotContain("GitHub status unavailable", page.Body!.TextContent);
    }

    [Fact]
    public async Task ARackReservationShowsNoneOfTheOutputOfTheNextCardInItsSlot()
    {
        using var factory = new SqliteFileTestFactory();
        TaskItem Work(int id, int claimedMinutesAgo) => new()
        {
            Id = id, Name = "Work " + id, Status = WorkStatus.InProgress, Assignee = "Demo · Codex · codex-1",
            ClaimedAt = DateTime.UtcNow.AddMinutes(-claimedMinutesAgo), UpdatedAt = DateTime.UtcNow
        };
        TaskItem[] Cards() => [Work(311, 2), Work(344, 5)];
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature { Name = "A", Project = new Project { Id = 37, Name = "First" }, Tasks = [.. Cards()] });
            db.Add(new FleetWorkPreview
            {
                MachineId = "pc:Demo", LaneId = "codex-1", TaskId = 311, Kind = "terminal", CapturedAt = DateTime.UtcNow,
                TerminalTail = "alpha | codex | PR #5 | fix/a | card #311\nsuccessor-output"
            });
            await db.SaveChangesAsync();
        }
        var rack = new HtmlParser().ParseDocument(await RenderAsync<FleetDashboard>(new Project { Id = 37, Name = "First" }, Cards(),
            TeamSnapshot.Empty(37) with { Machines = [Demo() with { Lanes = [new("codex-1", "working")] }] }, "rack", factory));
        Assert.Contains("successor-output", Assert.Single(rack.QuerySelectorAll("[data-testid='fleet-work-card-311']")).TextContent);
        Assert.All(rack.QuerySelectorAll("[data-testid='fleet-work-card-344']"), e => Assert.DoesNotContain("successor-output", e.TextContent));
        Assert.NotEmpty(rack.QuerySelectorAll("[data-testid='fleet-work-card-344']"));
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
            .AddScoped<FleetLiveService>()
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

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager(string uri) => Initialize("http://localhost/", uri);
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
