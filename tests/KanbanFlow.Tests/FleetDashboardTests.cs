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

namespace KanbanFlow.Tests;

public sealed class FleetDashboardTests
{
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
        var html = await RenderAsync<FleetDashboard>(project, cards, snapshot, layout: null);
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
        Project project, TaskItem[] cards, TeamSnapshot snapshot, string? layout) where T : IComponent
    {
        var uri = layout switch
        {
            "compact" => "http://localhost/project/10?view=fleet&fleetLayout=compact",
            "guided" => "http://localhost/project/10?view=fleet&fleetLayout=guided",
            _ => "http://localhost/project/10?view=fleet"
        };
        var nav = new TestNavigationManager(uri);
        using var factory = new SqliteFileTestFactory();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        await using var services = new ServiceCollection().AddLogging()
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
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        RenderFragment child = b =>
        {
            b.OpenComponent<T>(0);
            b.AddAttribute(1, "Project", project);
            b.AddAttribute(2, "Tasks", cards);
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
}
