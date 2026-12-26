using AngleSharp.Html.Parser;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetDashboardTests
{
    [Fact]
    public async Task GuidedFleetRemainsTheDefaultDashboard()
    {
        var project = new Project { Id = 10, Name = "BrewTopia", Features = [new() { Id = 1, ProjectId = 10, Name = "Ops" }] };
        var html = await RenderAsync<FleetDashboard>(project, [], TeamSnapshot.Empty(10), compactQuery: false);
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
        var html = await RenderAsync<FleetDashboard>(project, cards, snapshot, compactQuery: true);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-machine-table']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-registry']"));
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-attention']"));
        Assert.Contains("Needs attention", doc.Body!.TextContent);
        Assert.Contains("GamingPC", doc.Body.TextContent);
        Assert.Contains("33%", doc.Body.TextContent);
        Assert.Contains("12.4 GiB", doc.Body.TextContent);
        Assert.Contains("#1839", doc.Body.TextContent);
        Assert.Null(doc.QuerySelector("[data-testid='fleet-step-1']"));
        Assert.Null(doc.QuerySelector("[data-testid='fleet-card-1839']"));
    }

    private static async Task<string> RenderAsync<T>(
        Project project, TaskItem[] cards, TeamSnapshot snapshot, bool compactQuery) where T : IComponent
    {
        var nav = new TestNavigationManager(compactQuery
            ? "http://localhost/project/10?view=fleet&fleetLayout=compact"
            : "http://localhost/project/10?view=fleet");
        using var factory = new SqliteFileTestFactory();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .AddSingleton<NavigationManager>(nav)
            .AddSingleton(new FleetWorkerOptions())
            .AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString))
            .AddSingleton(TimeProvider.System)
            .AddScoped<FleetAssignmentStore>()
            .AddScoped<FleetLeaseStore>()
            .AddScoped<FleetLiveService>()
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
