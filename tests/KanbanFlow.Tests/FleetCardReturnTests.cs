using System.Reflection;
using KanbanFlow.Components.Pages;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using KanbanFlow.Services.ExternalSync;
using KanbanFlow.Services.Files;
using KanbanFlow.Services.Mail;
using KanbanFlow.Services.Workflows;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests;

public sealed class FleetCardReturnTests
{
    [Theory]
    [InlineData("/fleet", "/fleet")]
    [InlineData("/fleet?lane=CX&machine=pc%3ADesk", "/fleet?lane=CX&machine=pc%3ADesk")]
    [InlineData("/project/2?task=6", null)]
    [InlineData("https://evil.example/fleet", null)]
    [InlineData("//evil.example/fleet", null)]
    [InlineData("/fleet/../settings", null)]
    public void SafeFleetReturn_AllowsOnlyLocalFleetPaths(string input, string? expected) =>
        Assert.Equal(expected, FleetCardLinks.SafeFleetReturn(input));

    [Fact]
    public void FleetCardLink_CarriesTheLaneTheCardWasOpenedFrom()
    {
        var origin = FleetCardLinks.LanePath("pc:Desk", "CX");
        Assert.Equal("/fleet?lane=CX&machine=pc%3ADesk", origin);
        Assert.Equal(
            "/project/10?task=3620&from=" + Uri.EscapeDataString(origin),
            FleetCardLinks.WithFleetReturn("/project/10?task=3620", origin));
        Assert.Equal("/project/10?task=3620", FleetCardLinks.WithFleetReturn("/project/10?task=3620", "/project/10"));
    }

    [Fact]
    public async Task ClosingACardOpenedFromFleet_ReturnsToThatFleetLane()
    {
        using var factory = new SqliteTestFactory();
        int projectId, taskId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Fleet return" };
            var feature = new Feature { Name = "Ops", Project = project };
            var task = new TaskItem { Name = "Opened from Fleet", Feature = feature, Status = WorkStatus.Todo };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            projectId = project.Id;
            taskId = task.Id;
        }

        var origin = FleetCardLinks.LanePath("pc:Desk", "CX");
        var nav = new RecordingNavigationManager(
            $"http://localhost/project/{projectId}?task={taskId}&from={Uri.EscapeDataString(origin)}");
        await using var services = CreateServices(factory, nav);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);
            await (Task)Invoke(view, "OnDetailClose", true)!;
            Assert.Equal(origin, nav.LastUri);
        });
    }

    [Fact]
    public async Task ClosingACardOpenedFromTheBoard_StaysOnTheProject()
    {
        using var factory = new SqliteTestFactory();
        int projectId, taskId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Board return" };
            var feature = new Feature { Name = "Ops", Project = project };
            var task = new TaskItem { Name = "Opened from the board", Feature = feature, Status = WorkStatus.Todo };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            projectId = project.Id;
            taskId = task.Id;
        }

        var nav = new RecordingNavigationManager($"http://localhost/project/{projectId}?task={taskId}");
        await using var services = CreateServices(factory, nav);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);
            await (Task)Invoke(view, "OnDetailClose", true)!;
            Assert.Null(nav.LastUri);
            Assert.False(GetField<bool>(view, "detailPanelOpen"));
        });
    }

    private static ServiceProvider CreateServices(SqliteTestFactory factory, NavigationManager nav) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory)
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new WorkflowOptions())
            .AddScoped<WorkspaceService>()
            .AddScoped<IWorkspaceService>(sp => sp.GetRequiredService<WorkspaceService>())
            .AddSingleton(nav)
            .AddSupplyValueFromQueryProvider()
            .AddSingleton<IJSRuntime>(new NoopJsRuntime())
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .AddSingleton<ITaskService>(_ => new TaskService(factory))
            .AddSingleton(new FleetWorkerOptions())
            .AddSingleton<FleetHeartbeatStore>()
            .AddSingleton<WorkerLeaseService>()
            .AddSingleton(_ => new TaskAttachmentStorage(Path.Combine(Path.GetTempPath(), "kf-fleet-return-tests")))
            .AddSingleton<ITaskResourceService>(sp => new TaskResourceService(factory, sp.GetRequiredService<TaskAttachmentStorage>()))
            .AddSingleton<FleetAssignmentStore>()
            .AddSingleton<FleetProjectMemoryStore>()
            .AddSingleton<FleetHandoffStore>()
            .AddSingleton<FleetLeaseStore>()
            .AddSingleton<FleetWorkPreviewStore>()
            .AddSingleton<FleetAssignService>()
            .AddSingleton<FleetWorkQueueStore>()
            .AddSingleton<FleetWorkQueueService>()
            .AddSingleton<FleetCardStatusService>()
            .AddSingleton<FleetCardEventStore>()
            .AddSingleton<FleetPhaseEventStore>()
            .AddScoped<NeedsYouService>()
            .AddSingleton<FleetStuckCache>()
            .AddSingleton<FleetHandoffPipelineService>()
            .AddSingleton<WorkerActionService>()
            .AddSingleton<AzureVmDiscovery>()
            .AddSingleton<FleetLiveComposer>()
            .AddSingleton<FleetLiveService>()
            .AddSingleton<FleetRoutingService>()
            .AddSingleton<FleetCardActivityStore>()
            .AddSingleton<IProjectSyncService>(new DummyProjectSyncService())
            .AddSingleton<IHttpClientFactory>(new DummyHttpClientFactory())
            .AddSingleton<IMarkdownRenderer, MarkdownRenderer>()
            .AddSingleton(_ => new ProjectDocAssetStorage(Path.Combine(Path.GetTempPath(), "kf-fleet-return-tests")))
            .AddFileViewer(new FileViewerOptions(Path.Combine(Path.GetTempPath(), "kf-fleet-return-tests", "viewer-cache"), SofficePath: "off"))
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<SystemMapLoader>()
            .AddSingleton<ProjectPlanReportBuilder>()
            .AddSingleton<IHeadlessPdfRenderer, HeadlessBrowserPdfRenderer>()
            .AddScoped<ProjectPlanExportService>()
            .AddMailServices(new MailStorage(Path.Combine(Path.GetTempPath(), "kf-fleet-return-tests")),
                new MailCredentialProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()),
                new GoogleMailOptions(null, null, null), new MicrosoftMailOptions(null, null, MicrosoftMailOptions.DefaultTenant, null),
                MailSyncOptions.Default with { BackgroundEnabled = false })
            .BuildServiceProvider();

    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T GetField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, InstanceMembers)!.GetValue(target)!;
    private static object? Invoke(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, InstanceMembers, [typeof(bool)])!.Invoke(target, args);

    private sealed class ProjectViewRenderer(IServiceProvider services)
        : StaticHtmlRenderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public ProjectView? View { get; private set; }

        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode)
        {
            var instance = componentActivator.CreateInstance(componentType);
            if (componentType == typeof(ProjectView)) View = (ProjectView)instance;
            return instance;
        }
    }

    private sealed class RecordingNavigationManager : NavigationManager
    {
        public string? LastUri { get; private set; }
        public RecordingNavigationManager(string uri) => Initialize("http://localhost/", uri);
        protected override void NavigateToCore(string uri, bool forceLoad) => LastUri = uri;
    }

    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class DummyProjectSyncService : IProjectSyncService
    {
        public Task<ProjectSyncResult> SyncProjectAsync(int projectId, string actor = "sync", CancellationToken ct = default) =>
            Task.FromResult(new ProjectSyncResult(projectId, ProjectSyncProvider.None, ProjectSyncDirection.LocalOnly,
                true, 0, 0, 0, 0, 0, "ok", DateTime.UtcNow));
        public Task<int> SyncDueProjectsAsync(CancellationToken ct = default) => Task.FromResult(0);
    }
}
