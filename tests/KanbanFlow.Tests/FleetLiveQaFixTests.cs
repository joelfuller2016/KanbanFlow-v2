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

public sealed class FleetLiveQaFixTests
{
    [Fact]
    public async Task BannerQueuedCountMatchesTheQueuedColumnAndKeepsASpaceBeforeTheReason()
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
                new TaskItem { Id = 22, Name = "Waiting QA", Status = WorkStatus.Review, FeatureId = 1 });
            db.FleetWorkQueueItems.AddRange(
                new FleetWorkQueueItem { ProjectId = 10, TaskId = 21, Position = 1, QueuedBy = "owner", Status = FleetWorkQueueStatuses.Queued, Stage = FleetWorkQueueStages.Review, Role = FleetWorkQueueRoles.Reviewer },
                new FleetWorkQueueItem { ProjectId = 10, TaskId = 22, Position = 2, QueuedBy = "owner", Status = FleetWorkQueueStatuses.Queued, Stage = FleetWorkQueueStages.Qa, Role = FleetWorkQueueRoles.Qa });
            await db.SaveChangesAsync();
        }

        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var cards = new[]
        {
            new TaskItem { Id = 21, Name = "Waiting review", Status = WorkStatus.Review, FeatureId = 1 },
            new TaskItem { Id = 22, Name = "Waiting QA", Status = WorkStatus.Review, FeatureId = 1 }
        };
        var html = await RenderBoardAsync(project, cards, TeamSnapshot.Empty(10), factory);
        var doc = new HtmlParser().ParseDocument(html);
        var banner = doc.QuerySelector("[data-testid='fleet-queue-banner-top']")!.TextContent;
        Assert.Equal("0", doc.QuerySelector("[data-testid='fleet-column-queued'] b")!.TextContent.Trim());
        Assert.Contains("0 queued", banner);
        Assert.DoesNotContain("2 queued", banner);
        Assert.Contains("idle bot", banner);
        Assert.DoesNotContain("bot·", banner);
        Assert.DoesNotContain("bots·", banner);
        if (doc.QuerySelector("[data-testid='fleet-queue-reason-top']") is { } reason)
            Assert.StartsWith(" · ", reason.TextContent);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-count-agents']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-count-working']"));
    }

    [Fact]
    public async Task FirstPaintWithoutALiveSnapshotShowsSkeletonsInsteadOfFalseZeros()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var html = await RenderBoardWithoutTeamAsync(project, []);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-count-loading']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-banner-loading']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-board-skeleton']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-sidebar-skeleton']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-waiting-for-queue']"));
        Assert.DoesNotContain("0 building", doc.QuerySelector("[data-testid='fleet-queue-banner-top']")!.TextContent);
        Assert.DoesNotContain("Waiting for queue", doc.Body!.TextContent);
    }

    [Fact]
    public async Task HeaderWorkingCountMatchesWorkingHereForAHeartbeatLane()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var cards = new[]
        {
            new TaskItem { Id = 1816, Name = "Live heartbeat card", Status = WorkStatus.InProgress, FeatureId = 1, Assignee = "Dell · Codex · GP-codex-2" }
        };
        var snapshot = TeamSnapshot.Empty(10) with
        {
            Machines =
            [
                new("Dell", true)
                {
                    SampleAt = DateTimeOffset.UtcNow, FromHeartbeat = true, Reachable = true,
                    CurrentCardId = 1816
                }
            ]
        };
        var html = await RenderBoardAsync(project, cards, snapshot, factory: null);
        var doc = new HtmlParser().ParseDocument(html);
        var working = doc.QuerySelector("[data-testid='fleet-count-working']")!.TextContent;
        var agents = doc.QuerySelector("[data-testid='fleet-count-agents']")!.TextContent;
        var here = doc.QuerySelectorAll("[data-testid^='fleet-sidebar-bot-']").Length;
        Assert.True(here > 0);
        Assert.Contains(here.ToString(), working);
        Assert.Contains(here.ToString(), agents);
        Assert.DoesNotContain("0 working", working);
    }

    [Fact]
    public void QueueBadgeTooltipUsesCurrentFleetStateAndBoardCardsShowTheRealId()
    {
        var projectView = RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.razor");
        var card = RepositorySource.Read("src/KanbanFlow/Components/Shared/KanbanCard.razor");
        Assert.Contains("FleetStatusFor(taskId)?.Label ?? QueueBadgeFor(taskId)", projectView, StringComparison.Ordinal);
        Assert.Contains("FleetVisibleTaskIds()", projectView, StringComparison.Ordinal);
        Assert.Contains("FleetCardStatusComposer.ActiveBoardTaskIds", projectView, StringComparison.Ordinal);
        Assert.DoesNotContain("fleetCardStatusByTask.Keys", projectView, StringComparison.Ordinal);
        Assert.DoesNotContain("fleetStatusByTask", projectView, StringComparison.Ordinal);
        Assert.Contains("#@Task.Id", card, StringComparison.Ordinal);
        Assert.Contains("FleetStatus is null", card, StringComparison.Ordinal);
        Assert.DoesNotContain("LastStatus", card, StringComparison.Ordinal);
    }

    private static async Task<string> RenderBoardAsync(
        Project project, TaskItem[] cards, TeamSnapshot snapshot, SqliteFileTestFactory? factory)
    {
        using var owned = factory is null ? new SqliteFileTestFactory() : null;
        return await RenderAsync(project, cards, snapshot, factory ?? owned!, withTeam: true);
    }

    private static async Task<string> RenderBoardWithoutTeamAsync(Project project, TaskItem[] cards)
    {
        using var factory = new SqliteFileTestFactory();
        return await RenderAsync(project, cards, TeamSnapshot.Empty(project.Id), factory, withTeam: false);
    }

    private static async Task<string> RenderAsync(
        Project project, TaskItem[] cards, TeamSnapshot snapshot, SqliteFileTestFactory factory, bool withTeam)
    {
        var nav = new TestNavigationManager("http://localhost/project/10?view=fleet&fleetLayout=board");
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-qa-{Guid.NewGuid():N}");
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
            .AddSingleton<IJSRuntime, FleetDashboardTests.NullJsRuntime>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        RenderFragment child = b =>
        {
            b.OpenComponent<FleetDashboard>(0);
            b.AddAttribute(1, "Project", project);
            b.AddAttribute(2, "Tasks", cards);
            b.CloseComponent();
        };
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (!withTeam)
            {
                var bare = await renderer.RenderComponentAsync<FleetDashboard>(
                    ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        ["Project"] = project,
                        ["Tasks"] = cards
                    }));
                return bare.ToHtmlString();
            }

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
}
