using System.Reflection;
using AngleSharp.Html.Parser;
using KanbanFlow.Components.Pages;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using KanbanFlow.Services.ExternalSync;
using KanbanFlow.Services.Files;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests;

public sealed class FleetOverviewAndBadgeTests
{
    [Fact]
    public void OverviewCountsLiveMachinesAndKeepsAssignmentLinksInsideKnownProjects()
    {
        var now = DateTimeOffset.Parse("2026-12-27T04:00:00Z");
        var live = FleetLiveService.Build(
            new FleetInventory(now, true,
            [
                new TeamMachine("Birch", true) { SampleAt = now },
                new TeamMachine("Cedar", false) { SampleAt = now }
            ]),
            [
                new FleetMachineRecord("pc:Birch", "Birch", now, now, now),
                new FleetMachineRecord("pc:Cedar", "Cedar", now, now, now),
                new FleetMachineRecord("pc:Aspen", "Aspen", now, now, null)
            ],
            [
                new FleetAssignment(1, "pc:Birch", 7, "KanbanFlow", 1, 0, ["Claude"], true, now, now),
                new FleetAssignment(2, "pc:Birch", 99, "Hidden", 1, 0, ["Codex"], true, now, now),
                new FleetAssignment(3, "pc:Cedar", 7, "KanbanFlow", 1, 0, ["Claude"], false, now, now)
            ],
            [], workers: new Dictionary<string, FleetWorkerPresence>
            {
                ["pc:Birch"] = new(new() { MachineName = "Birch", ReceivedAt = now.UtcDateTime }, true)
            });

        var overview = FleetOverviewComposer.Compose(live,
        [
            new FleetOverviewProject(7, "KanbanFlow", "Heystack")
        ]);

        Assert.Equal(3, overview.MachineCount);
        Assert.Equal(1, overview.OnlineCount);
        Assert.Equal(1, overview.OfflineCount);
        Assert.Equal(1, overview.UnknownCount);

        var birch = Assert.Single(overview.Machines, m => m.MachineId == "pc:Birch");
        var birchProject = Assert.Single(birch.Projects);
        Assert.Equal(7, birchProject.ProjectId);
        Assert.Equal("Heystack", birchProject.Organization);
        Assert.DoesNotContain(birch.Projects, p => p.ProjectId == 99);

        var cedar = Assert.Single(overview.Machines, m => m.MachineId == "pc:Cedar");
        Assert.False(Assert.Single(cedar.Projects).Enabled);
        Assert.Empty(Assert.Single(overview.Machines, m => m.MachineId == "pc:Aspen").Projects);
    }

    [Fact]
    public async Task FleetOverviewPageRendersCountsAndProjectFleetLinks()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId;
        await using (var db = factory.CreateDbContext())
        {
            var organization = new Organization { Name = "Heystack", NameKey = "heystack" };
            var project = new Project { Name = "KanbanFlow", Organization = organization, Company = "Heystack" };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new("pc:Birch", "Birch"));
        await store.UpsertAsync(new("pc:Birch", projectId, 1, 0, ["Claude", "Codex"], true));

        var html = await RenderOverviewAsync(factory);
        var doc = new HtmlParser().ParseDocument(html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-overview']"));
        Assert.Contains("Birch", html);
        Assert.NotNull(doc.QuerySelector("[data-testid='fleet-overview-online']"));
        var link = doc.QuerySelector($"[data-testid='fleet-overview-project-pc:Birch-{projectId}']");
        Assert.NotNull(link);
        Assert.Equal($"/project/{projectId}?view=fleet", link.GetAttribute("href"));
        Assert.Contains("Heystack", link.TextContent);
    }

    [Fact]
    public void UnreportedCapabilitiesUseOneAwaitingHeartbeatBadge()
    {
        var machine = Machine("pc:Birch", []);
        Assert.True(FleetCliBadges.AwaitingHeartbeat(machine));
        Assert.Empty(FleetCliBadges.ReportedBadges(machine));
        Assert.Equal("CLIs: awaiting heartbeat", FleetCliBadges.AwaitingHeartbeatLabel);
    }

    [Fact]
    public void ReportedCapabilitiesKeepIndividualCliBadgesAndDoNotInventMissingOnesAsUnknown()
    {
        var machine = Machine("pc:Birch", [new("codex", "Codex", "0.9", "ok", true)]);
        Assert.False(FleetCliBadges.AwaitingHeartbeat(machine));
        var badges = FleetCliBadges.ReportedBadges(machine);
        Assert.Equal(3, badges.Count);
        Assert.Contains(badges, c => c.Name == "codex" && c.Available);
        Assert.Contains(badges, c => c.Name == "claude" && !c.Available && c.Status is null);
        Assert.DoesNotContain(badges, FleetCliBadges.IsUnknown);
    }

    [Fact]
    public async Task FleetRegistryShowsAwaitingHeartbeatUntilAnyCliIsReported()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Projects.Add(new Project { Id = 10, Name = "BrewTopia" });
            await db.SaveChangesAsync();
        }

        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new("pc:Birch", "Birch"));

        var unreported = await RenderRegistryAsync(factory, 10);
        Assert.Contains("CLIs: awaiting heartbeat", unreported);
        Assert.Contains("data-testid=\"fleet-cli-awaiting-pc:Birch\"", unreported);
        Assert.DoesNotContain("Claude · unknown", unreported);
        Assert.DoesNotContain("Codex · unknown", unreported);
        Assert.DoesNotContain("Antigravity/agy · unknown", unreported);

        await store.HeartbeatAsync(new("pc:Birch", "Birch",
            [new("claude", "2.1", "ok", true), new("codex", Status: "missing", Available: false)]));
        var reported = await RenderRegistryAsync(factory, 10);
        Assert.DoesNotContain("data-testid=\"fleet-cli-awaiting-pc:Birch\"", reported);
        Assert.Contains("data-testid=\"fleet-cli-pc:Birch-claude\"", reported);
        Assert.Contains("data-testid=\"fleet-cli-pc:Birch-codex\"", reported);
        Assert.Contains("data-testid=\"fleet-cli-pc:Birch-agy\"", reported);
        Assert.Contains("cli-on", reported);
        Assert.Contains("cli-off", reported);
    }

    [Fact]
    public async Task ChangingStatusRefreshesTheDetailHeaderBadgeWithoutAReload()
    {
        using var factory = new SqliteTestFactory();
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Board", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem { Name = "Refresh badge", Feature = feature, Status = WorkStatus.Todo };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }

        TaskItem loaded;
        await using (var db = factory.CreateDbContext())
        {
            loaded = await db.Tasks.AsNoTracking()
                .Include(t => t.AcceptanceCriteria)
                .Include(t => t.Comments)
                .Include(t => t.Attachments)
                .Include(t => t.Dependencies)
                .Include(t => t.Subtasks)
                .Include(t => t.ExternalLinks)
                .SingleAsync(t => t.Id == taskId);
        }

        await using var services = BuildTaskDetailServices(factory);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var rendered = await renderer.Dispatcher.InvokeAsync(() =>
            renderer.RenderComponentAsync<TaskDetailPanel>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(TaskDetailPanel.Task)] = loaded,
                    [nameof(TaskDetailPanel.IsOpen)] = true
                })));

        var before = await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
        Assert.Contains("data-testid=\"task-detail-status-pill\"", before);
        Assert.Contains(">To Do<", before);
        Assert.Contains("data-testid=\"worker-bar-header\"", before);
        Assert.Contains("Complete the Fleet brief first.", before);

        var panel = GetComponent<TaskDetailPanel>(renderer, rendered);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var method = typeof(TaskDetailPanel).GetMethod("ApplyStatusAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            await (Task)method.Invoke(panel, [WorkStatus.Review, null])!;
        });

        var after = await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
        var doc = new HtmlParser().ParseDocument(after);
        var pill = doc.QuerySelector("[data-testid='task-detail-status-pill']");
        Assert.NotNull(pill);
        Assert.Equal("Review", pill.GetAttribute("data-status"));
        Assert.Equal("Review", pill.TextContent.Trim());
        Assert.Equal(WorkStatus.Review, panel.Task!.Status);

        await using var verify = factory.CreateDbContext();
        Assert.Equal(WorkStatus.Review, (await verify.Tasks.SingleAsync(t => t.Id == taskId)).Status);
    }

    private static FleetLiveMachine Machine(string id, IReadOnlyList<FleetCliCapability> capabilities) =>
        new(id, id[3..], "pc", "online", true, DateTimeOffset.UtcNow, [], [], [], [], [], capabilities, ["any"], null);

    private sealed class FleetNavigation : NavigationManager
    {
        public FleetNavigation(string path) => Initialize("http://localhost/", "http://localhost" + path);
    }

    [Theory]
    [InlineData("/fleet", false)]
    [InlineData("/fleet?view=classic", true)]
    public async Task FleetRouteDefaultsToAllProjectsAndKeepsClassicList(string path, bool classic)
    {
        using var factory = new SqliteFileTestFactory();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<NavigationManager>(new FleetNavigation(path))
            .AddSupplyValueFromQueryProvider()
            .AddSingleton<IJSRuntime, NoopJsRuntime>()
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory)
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new FleetWorkerOptions())
            .AddSingleton<FleetHeartbeatStore>()
            .AddSingleton<AzureVmDiscovery>()
            .AddSingleton<FleetLiveComposer>()
            .AddScoped<FleetAssignmentStore>()
            .AddScoped<FleetLeaseStore>()
            .AddScoped<FleetLiveService>()
            .AddScoped<FleetWorkQueueStore>()
            .AddScoped<FleetPhaseEventStore>()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddScoped<NeedsYouService>()
            .AddSingleton<FleetStuckCache>()
            .BuildServiceProvider();
        await using var renderer = new Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure.StaticHtmlRenderer(
            services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(new KanbanFlow.Components.Pages.FleetOverview(), ParameterView.Empty);
            await root.QuiescenceTask;
            return root.ToHtmlString();
        });
        Assert.Equal(classic, html.Contains("data-testid=\"fleet-overview\""));
        Assert.Equal(!classic, html.Contains("All projects"));
        Assert.Equal(!classic, html.Contains("Classic machine list"));
        Assert.Equal(!classic, html.Contains("aria-label=\"Fleet map\""));
    }

    private static async Task<string> RenderOverviewAsync(SqliteFileTestFactory factory)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString))
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new FleetWorkerOptions())
            .AddSingleton<FleetHeartbeatStore>()
            .AddSingleton<AzureVmDiscovery>()
            .AddSingleton<FleetLiveComposer>()
            .AddScoped<FleetAssignmentStore>()
            .AddScoped<FleetLeaseStore>()
            .AddScoped<FleetLiveService>()
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<FleetOverviewPanel>();
            return rendered.ToHtmlString();
        });
    }

    private static async Task<string> RenderRegistryAsync(SqliteFileTestFactory factory, int projectId)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString))
            .AddSingleton(TimeProvider.System)
            .AddScoped<FleetAssignmentStore>()
            .AddScoped<FleetLeaseStore>()
            .AddScoped<FleetLiveService>()
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<FleetRegistry>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(FleetRegistry.ProjectId)] = projectId }));
            return rendered.ToHtmlString();
        });
    }

    private static ServiceProvider BuildTaskDetailServices(SqliteTestFactory factory)
    {
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-status-badge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory)
            .AddSingleton<IJSRuntime, NoopJsRuntime>()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new FleetWorkerOptions())
            .AddSingleton<FleetHeartbeatStore>()
            .AddSingleton(new TaskAttachmentStorage(attachments))
            .AddSingleton<ITaskService>(_ => new TaskService(factory))
            .AddScoped<WorkerLeaseService>()
            .AddSingleton<SystemMapLoader>()
            .AddScoped<ITaskResourceService, TaskResourceService>()
            .AddScoped<FleetAssignmentStore>()
            .AddScoped<FleetLeaseStore>()
            .AddScoped<FleetHandoffStore>()
            .AddScoped<FleetWorkQueueStore>()
            .AddScoped<FleetCardEventStore>()
            .AddScoped<CardFinishLabels>()
            .AddScoped<FleetHandoffPipelineService>()
            .AddScoped<WorkerActionService>()
            .AddScoped<FleetPhaseEventStore>()
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .AddScoped<FleetRoutingService>()
            .AddScoped<FleetCardActivityStore>()
            .AddSingleton<IFileViewerService, UnusedFileViewerService>()
            .AddSingleton<IMarkdownRenderer, MarkdownRenderer>()
            .BuildServiceProvider();
    }

    private static T GetComponent<T>(HtmlRenderer renderer, Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent rendered) where T : class
    {
        var inner = typeof(HtmlRenderer).GetField("_passiveHtmlRenderer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
        var componentId = (int)typeof(Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent)
            .GetField("_componentId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rendered)!;
        var getState = inner.GetType().GetMethod("GetComponentState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(int)]);
        var state = getState!.Invoke(inner, [componentId])!;
        return (T)state.GetType().GetProperty("Component")!.GetValue(state)!;
    }

    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;
    }

    private sealed class UnusedFileViewerService : IFileViewerService
    {
        public FileViewerCapabilities GetCapabilities() => throw new InvalidOperationException("File viewer is unused in this test.");
        public Task<FileViewerDescriptor> DescribeAsync(FileViewerSource source, CancellationToken ct = default) =>
            throw new InvalidOperationException("File viewer is unused in this test.");
        public Task<string> RenderMarkdownAsync(FileViewerSource source, CancellationToken ct = default) =>
            throw new InvalidOperationException("File viewer is unused in this test.");
        public Task<FileViewerPdf> GetPdfAsync(FileViewerSource source, CancellationToken ct = default) =>
            throw new InvalidOperationException("File viewer is unused in this test.");
    }
}
