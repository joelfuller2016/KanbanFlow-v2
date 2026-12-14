using System.Reflection;
using KanbanFlow.Components.Pages;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using KanbanFlow.Services;
using KanbanFlow.Services.Workflows;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests;

public sealed class ProjectOutlineCancellationTests
{
    [Fact]
    public async Task CancelledReveal_DoesNotPoisonSharedImport()
    {
        var runtime = new Runtime();
        await using var interop = new ProjectOutlineInterop(runtime);
        using var cancelled = new CancellationTokenSource();
        var reveal = interop.RevealAsync(default, 1, false, cancelled.Token).AsTask();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reveal);
        var module = new Module();
        runtime.Import.SetResult(module);
        using var current = new CancellationTokenSource();
        await interop.RevealAsync(default, 2, true, current.Token);
        Assert.Equal(1, runtime.Imports);
        Assert.Equal(current.Token, module.Token);
    }

    [Fact]
    public async Task RevealCancellation_ReachesTheJavaScriptInvocation()
    {
        var runtime = new Runtime();
        var module = new Module { WaitForCancellation = true };
        runtime.Import.SetResult(module);
        await using var interop = new ProjectOutlineInterop(runtime);
        using var cancellation = new CancellationTokenSource();
        var reveal = interop.RevealAsync(default, 1, true, cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reveal);
        Assert.Equal(cancellation.Token, module.Token);
    }

    [Fact]
    public async Task ShowInOutline_SetsMissingTargetNotice_WhenSelectedItemDeletedAndNoNewerSelectionOccurred()
    {
        using var sqlFactory = new SqliteTestFactory();
        var deferredFactory = new DeferredDbFactory(sqlFactory);

        int projectId;
        TaskItem taskA;
        await using (var db = await sqlFactory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Outline Reveal Missing Target" };
            var feature = new Feature { Name = "F1", Project = project };
            taskA = new TaskItem { Name = "Task A", Feature = feature, Status = WorkStatus.Todo };
            db.AddRange(project, feature, taskA);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var services = CreateProjectViewServices(sqlFactory, deferredFactory);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(
                typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await output.QuiescenceTask;

            var view = Assert.IsType<ProjectView>(renderer.View);
            InvokeMethod(view, "OpenTaskDetail", taskA, null, false);
            Assert.True(GetField<bool>(view, "detailPanelOpen"));

            await using (var deleteDb = await sqlFactory.CreateDbContextAsync())
            {
                await deleteDb.Tasks.Where(t => t.Id == taskA.Id).ExecuteDeleteAsync();
            }

            await Assert.IsAssignableFrom<Task>(InvokeMethod(view, "ShowInOutline"));

            Assert.False(GetField<bool>(view, "detailPanelOpen"));
            Assert.False(GetField<bool>(view, "outlineOpen"));
            Assert.True(GetField<bool>(view, "outlineRevealUnavailable"));
            Assert.True(GetField<bool>(view, "outlineRevealFocusPending"));
            Assert.Null(GetField<int?>(view, "pendingDetailFocusReturnTaskId"));
        });
    }

    [Fact]
    public async Task ShowInOutline_DoesNotOverwriteNewerDetailsSelectionDuringReload()
    {
        using var sqlFactory = new SqliteTestFactory();
        var deferredFactory = new DeferredDbFactory(sqlFactory);

        int projectId;
        TaskItem taskA;
        TaskItem taskB;
        await using (var db = await sqlFactory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Outline Reveal Race" };
            var feature = new Feature { Name = "F1", Project = project };
            taskA = new TaskItem { Name = "Task A", Feature = feature, Status = WorkStatus.Todo };
            taskB = new TaskItem { Name = "Task B", Feature = feature, Status = WorkStatus.Todo };
            db.AddRange(project, feature, taskA, taskB);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var services = CreateProjectViewServices(sqlFactory, deferredFactory);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(
                typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await output.QuiescenceTask;

            var view = Assert.IsType<ProjectView>(renderer.View);
            SetField(view, "outlineOpen", true);
            InvokeMethod(view, "OpenTaskDetail", taskA, null, false);

            await using (var deleteDb = await sqlFactory.CreateDbContextAsync())
            {
                await deleteDb.Tasks.Where(t => t.Id == taskA.Id).ExecuteDeleteAsync();
            }

            var deferredReload = deferredFactory.DeferNextCreate();
            var showTask = Assert.IsAssignableFrom<Task>(InvokeMethod(view, "ShowInOutline"));
            Assert.False(showTask.IsCompleted);

            // Simulate user opening Task B's Details panel while OnDetailClose -> LoadProject awaits.
            InvokeMethod(view, "OpenTaskDetail", taskB, null, false);

            deferredReload.SetResult(await sqlFactory.CreateDbContextAsync());
            await showTask;

            Assert.True(GetField<bool>(view, "outlineOpen"));
            Assert.False(GetField<bool>(view, "outlineRevealUnavailable"));
            Assert.False(GetField<bool>(view, "outlineRevealFocusPending"));
            Assert.True(GetField<bool>(view, "detailPanelOpen"));
            Assert.Equal(taskB.Id, GetField<TaskItem?>(view, "selectedTask")?.Id);
            Assert.Null(GetField<int?>(view, "pendingDetailFocusReturnTaskId"));
        });
    }

    private static ServiceProvider CreateProjectViewServices(SqliteTestFactory sqlFactory, IDbContextFactory<AppDbContext> deferredFactory) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton<IDbContextFactory<AppDbContext>>(deferredFactory)
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new WorkflowOptions())
            .AddScoped<WorkspaceService>()
            .AddScoped<IWorkspaceService>(sp => sp.GetRequiredService<WorkspaceService>())
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .AddSingleton<IJSRuntime>(new NoopJsRuntime())
            .AddSingleton<ITaskService>(_ => new TaskService(sqlFactory))
            .AddSingleton<IHttpClientFactory>(new DummyHttpClientFactory())
            .AddSingleton<IMarkdownRenderer, MarkdownRenderer>()
            .BuildServiceProvider();

    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T GetField<T>(object target, string name) => (T)target.GetType().GetField(name, InstanceMembers)!.GetValue(target)!;
    private static void SetField(object target, string name, object? value) => target.GetType().GetField(name, InstanceMembers)!.SetValue(target, value);
    private static object? InvokeMethod(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, InstanceMembers, null, args.Select(a => a?.GetType() ?? typeof(int?)).ToArray(), null) is { } exact
            ? exact.Invoke(target, args)
            : target.GetType().GetMethod(name, InstanceMembers)!.Invoke(target, args);

    private sealed class ProjectViewRenderer(IServiceProvider services)
        : StaticHtmlRenderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public ProjectView? View { get; private set; }

        protected override IComponent ResolveComponentForRenderMode(
            Type componentType,
            int? parentComponentId,
            IComponentActivator componentActivator,
            IComponentRenderMode renderMode)
        {
            var instance = componentActivator.CreateInstance(componentType);
            if (componentType == typeof(ProjectView))
                View = (ProjectView)instance;
            return instance;
        }
    }

    private sealed class DeferredDbFactory(IDbContextFactory<AppDbContext> inner) : IDbContextFactory<AppDbContext>
    {
        private TaskCompletionSource<AppDbContext>? nextCreate;

        public TaskCompletionSource<AppDbContext> DeferNextCreate()
        {
            nextCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return nextCreate;
        }

        public AppDbContext CreateDbContext() => inner.CreateDbContext();

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            if (nextCreate is { } deferred)
            {
                nextCreate = null;
                return deferred.Task;
            }
            return inner.CreateDbContextAsync(cancellationToken);
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/project/1");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class Runtime : IJSRuntime
    {
        public TaskCompletionSource<IJSObjectReference> Import { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Imports { get; private set; }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Equal("import", identifier);
            Assert.False(cancellationToken.CanBeCanceled);
            Imports++;
            return (TValue)await Import.Task;
        }
    }

    private sealed class Module : IJSObjectReference
    {
        public CancellationToken Token { get; private set; }
        public bool WaitForCancellation { get; init; }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Equal("revealSelection", identifier);
            Token = cancellationToken;
            if (WaitForCancellation) await Task.Delay(Timeout.Infinite, cancellationToken);
            return default!;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
