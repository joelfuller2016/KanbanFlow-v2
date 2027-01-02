using System.Reflection;
using System.Text.Json;
using KanbanFlow.Components.Pages;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using KanbanFlow.Services.ExternalSync;
using KanbanFlow.Services.Mail;
using KanbanFlow.Services.Files;
using KanbanFlow.Services.Workflows;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
    public async Task DisposeAsync_DoesNotBlock_WhenModuleImportIsPending_AndDisposesIfImportLaterResolves()
    {
        var runtime = new Runtime();
        var interop = new ProjectOutlineInterop(runtime);
        using var bindCts = new CancellationTokenSource();
        var bindTask = interop.BindBoardLinkAsync(default, bindCts.Token).AsTask();
        bindCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bindTask);

        // Dispose must return immediately without awaiting an unresolved module import.
        await interop.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

        var module = new Module();
        runtime.Import.SetResult(module);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (module.DisposeCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(1, module.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_BoundsHangingUnbindCall_DuringCircuitDisconnect()
    {
        var runtime = new Runtime();
        var module = new Module
        {
            WaitForCancellation = true,
            WaitForCancellationIdentifier = "unbindBoardLink"
        };
        runtime.Import.SetResult(module);
        var interop = new ProjectOutlineInterop(runtime);
        await interop.BindBoardLinkAsync(default);

        await interop.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("unbindBoardLink", module.LastIdentifier);
        Assert.True(module.Token.CanBeCanceled);
        Assert.True(module.Token.IsCancellationRequested);
        Assert.Equal(1, module.DisposeCount);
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

    [Fact]
    public async Task ShowInOutline_AbortsReveal_WhenNewerSelectionOccursDuringPersistSidebarState()
    {
        using var sqlFactory = new SqliteTestFactory();
        var js = new BlockingJsRuntime();

        int projectId;
        TaskItem taskA;
        TaskItem taskB;
        await using (var db = await sqlFactory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Outline Sidebar Race" };
            var feature = new Feature { Name = "F1", Project = project };
            taskA = new TaskItem { Name = "Task A", Feature = feature, Status = WorkStatus.Todo };
            taskB = new TaskItem { Name = "Task B", Feature = feature, Status = WorkStatus.Todo };
            db.AddRange(project, feature, taskA, taskB);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var services = CreateProjectViewServices(sqlFactory, sqlFactory, js);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(
                typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await output.QuiescenceTask;

            var view = Assert.IsType<ProjectView>(renderer.View);
            SetField(view, "hasRenderedInteractively", true);
            InvokeMethod(view, "OpenTaskDetail", taskA, null, false);

            var deferredPersist = js.DeferIdentifier("KanbanFlow.setProjectSidebarState");
            var showTask = Assert.IsAssignableFrom<Task>(InvokeMethod(view, "ShowInOutline"));
            await deferredPersist.Started.Task;

            InvokeMethod(view, "SelectTaskFromDetailPanel", taskB);
            var revealAfterSelect = GetField<int>(view, "outlineRevealRequest");

            deferredPersist.Release();
            await showTask;

            Assert.Equal(revealAfterSelect, GetField<int>(view, "outlineRevealRequest"));
            Assert.True(GetField<bool>(view, "detailPanelOpen"));
            Assert.Equal(taskB.Id, GetField<TaskItem?>(view, "selectedTask")?.Id);
        });
    }

    [Fact]
    public async Task ToggleDesktopOutlineAsync_AbortsReveal_WhenGenerationAdvancesDuringPersistSidebarState()
    {
        using var sqlFactory = new SqliteTestFactory();
        var js = new BlockingJsRuntime();

        int projectId;
        TaskItem taskA;
        await using (var db = await sqlFactory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Toggle Outline Race" };
            var feature = new Feature { Name = "F1", Project = project };
            taskA = new TaskItem { Name = "Task A", Feature = feature, Status = WorkStatus.Todo };
            db.AddRange(project, feature, taskA);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var services = CreateProjectViewServices(sqlFactory, sqlFactory, js);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(
                typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await output.QuiescenceTask;

            var view = Assert.IsType<ProjectView>(renderer.View);
            SetField(view, "hasRenderedInteractively", true);
            SetField(view, "outlineCollapsed", true);

            var deferredPersist = js.DeferIdentifier("KanbanFlow.setProjectSidebarState");
            var toggleTask = Assert.IsAssignableFrom<Task>(InvokeMethod(view, "ToggleDesktopOutlineAsync"));
            await deferredPersist.Started.Task;

            InvokeMethod(view, "OpenTaskDetail", taskA, null, false);
            var revealBeforeResume = GetField<int>(view, "outlineRevealRequest");

            deferredPersist.Release();
            await toggleTask;

            Assert.Equal(revealBeforeResume, GetField<int>(view, "outlineRevealRequest"));
        });
    }

    [Theory]
    [InlineData("blocked", true)]
    [InlineData("ready", false)]
    public async Task BoardReadinessIncludesFleetFailuresAndUnfinishedDependencies(string mode, bool blocked)
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Ops", Project = new Project { Name = "Board" } };
        var ready = new TaskItem { Name = "Ready", Feature = feature };
        var waiting = new TaskItem { Name = "Waiting", Feature = feature };
        waiting.Dependencies.Add(new() { Project = feature.Project, DependsOnTaskItem = ready });
        var stuck = new TaskItem { Name = "QA failed", Feature = feature };
        db.AddRange(ready, waiting, stuck, new TaskItem { Name = "Child", Feature = feature, ParentTask = ready });
        await db.SaveChangesAsync();
        db.FleetCardPipelines.Add(new() { TaskId = stuck.Id, ProjectId = feature.ProjectId, QaPassed = false });
        await db.SaveChangesAsync();

        var url = $"http://localhost/project/{feature.ProjectId}?blocked={mode}";
        await using var services = CreateProjectViewServices(factory, factory, navUri: url);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var board = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = feature.ProjectId }));
            await board.QuiescenceTask;
            var doc = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(board.ToHtmlString());
            var titles = doc.QuerySelectorAll(".board-card-title").Select(t => t.TextContent.Trim()).ToHashSet();
            if (blocked)
            {
                Assert.Contains("Showing 2 of 4 tasks", doc.Body!.TextContent);
                Assert.Contains("Filters: 2/4", doc.Body.TextContent);
            }
            Assert.Equal(blocked, titles.Contains(stuck.Name));
            Assert.Equal(blocked, titles.Contains(waiting.Name));
            Assert.Equal(!blocked, titles.Contains(ready.Name));
        });
    }

    [Fact]
    public async Task BoardShowsRecordedDoneDatesNewestFirstAndLeavesMissingDatesBlank()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Ops", Project = new Project { Name = "Board" } };
        foreach (var day in new[] { 0, 14, 15 })
            db.Tasks.Add(new() { Name = $"Card {day}", Feature = feature, Status = WorkStatus.Done,
                CompletedAt = day == 0 ? null : new DateTime(2026, 12, day, 12, 0, 0, DateTimeKind.Utc) });
        await db.SaveChangesAsync();
        await using var services = CreateProjectViewServices(factory, factory);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var board = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = feature.ProjectId }));
            await board.QuiescenceTask;
            var doc = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(board.ToHtmlString());
            Assert.Equal(3, doc.QuerySelectorAll(".board-card").Length);
            Assert.Equal(["Done Dec 15", "Done Dec 14"], doc.QuerySelectorAll(".board-card time").Select(t => t.TextContent));
        });
    }

    [Fact]
    public async Task DeepLinkLoadsOnlyTheRequestedEditingGraphWithinItsProject()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Ops", Project = new Project { Name = "Project" } };
        var card = new TaskItem { Name = "Requested", Feature = feature,
            AcceptanceCriteria = [new() { Text = "Check" }], Subtasks = [new() { Text = "Step" }],
            Attachments = [new() { SourceUrl = "https://example.org" }] };
        db.AddRange(card, new TaskItem { Name = "Unrelated", Feature = feature });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Null(await ProjectView.LoadLinkedTaskAsync(db, feature.ProjectId + 1, card.Id, default));
        var loaded = await ProjectView.LoadLinkedTaskAsync(db, feature.ProjectId, card.Id, default);
        Assert.NotNull(loaded);
        Assert.Equal("Project", loaded.Feature.Project.Name);
        Assert.Single(loaded.AcceptanceCriteria);
        Assert.Single(loaded.Subtasks);
        Assert.Single(loaded.Attachments);
        Assert.Single(db.Tasks.Local);
        Assert.Same(loaded, Assert.Single(loaded.Feature.Tasks));
    }

    [Fact]
    public async Task DeepLinkPrerenderShowsCardLoadingWithoutBuildingBoard()
    {
        using var factory = new SqliteTestFactory();
        await using var services = CreateProjectViewServices(factory, factory, navUri: "http://localhost/project/1?task=42");
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = 1 }));
            await page.QuiescenceTask;
            Assert.Contains("Loading card", page.ToHtmlString());
            Assert.DoesNotContain("Project not found", page.ToHtmlString());
        });
    }

    [Fact]
    public async Task FleetViewLeavesOutlineTasksCollapsedOnFirstLoad()
    {
        using var factory = new SqliteTestFactory();
        int projectId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Fleet outline" };
            var feature = new Feature { Name = "Ops", Project = project };
            db.AddRange(project, feature,
                new TaskItem { Name = "Hidden outline card", Feature = feature, Status = WorkStatus.Todo });
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var fleetServices = CreateProjectViewServices(factory, factory, navUri: $"http://localhost/project/{projectId}?view=fleet");
        await using var fleetRenderer = new ProjectViewRenderer(fleetServices);
        await fleetRenderer.Dispatcher.InvokeAsync(async () =>
        {
            var fleet = fleetRenderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await fleet.QuiescenceTask;
            var fleetHtml = fleet.ToHtmlString();
            Assert.Contains("data-testid=\"fleet-dashboard\"", fleetHtml);
            Assert.DoesNotContain("Open task details for Hidden outline card", fleetHtml);
            Assert.DoesNotContain("Hidden outline card", fleetHtml);
        });

        await using var boardServices = CreateProjectViewServices(factory, factory);
        await using var boardRenderer = new ProjectViewRenderer(boardServices);
        await boardRenderer.Dispatcher.InvokeAsync(async () =>
        {
            var board = boardRenderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await board.QuiescenceTask;
            Assert.Contains("Open task details for Hidden outline card", board.ToHtmlString());
        });
    }

    [Fact]
    public async Task DetailSaveAndDrag_RefreshColumnHeadingsAndOpenWorkPanel()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var project = new Project { Name = "Live board" };
        var task = new TaskItem
        {
            Name = "Check the build", Feature = new Feature { Name = "Board", Project = project },
            Status = WorkStatus.InProgress, Assignee = "bot", ClaimedBy = "bot", ClaimedAt = DateTime.UtcNow
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();
        await using var services = CreateProjectViewServices(factory, factory);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = project.Id }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);
            void CheckCount(WorkStatus status, int count)
            {
                var html = output.ToHtmlString();
                var heading = $"board-column-{status}-heading";
                Assert.Contains($"aria-labelledby=\"{heading}\"", html);
                var start = html.IndexOf($"id=\"{heading}\"", StringComparison.Ordinal);
                Assert.True(start >= 0);
                var end = html.IndexOf("</h3>", start, StringComparison.Ordinal);
                Assert.Contains($">{count}<span", html[start..end]);
            }

            await Assert.IsAssignableFrom<Task>(InvokeMethod(view, "ShowActiveWorkAsync"));
            CheckCount(WorkStatus.InProgress, 1);
            Assert.Equal(1, GetField<ActiveWorkSnapshot>(view, "aiActiveWork").Totals.ActiveClaimCount);

            // Match a detail save: both the persisted task and its bound instance change
            // before the parent receives the event. A queue read can already be in flight.
            task.Status = WorkStatus.Review;
            task.ClaimedBy = null;
            task.ClaimedAt = null;
            await db.SaveChangesAsync();
            Assert.Single(GetField<List<TaskItem>>(view, "filteredTasks")).Status = WorkStatus.Review;
            SetField(view, "aiLoading", true);
            await EventCallback.Factory.Create(view, () =>
                Assert.IsAssignableFrom<Task>(InvokeMethod(view, "OnTaskUpdated"))).InvokeAsync();
            CheckCount(WorkStatus.InProgress, 0);
            CheckCount(WorkStatus.Review, 1);
            Assert.Equal(0, GetField<ActiveWorkSnapshot>(view, "aiActiveWork").Totals.ActiveClaimCount);
            Assert.False(GetField<bool>(view, "aiLoading"));

            await view.OnCardMoved(task.Id, nameof(WorkStatus.Todo), 0);
            Assert.Null(GetField<string?>(view, "moveError"));
            CheckCount(WorkStatus.Review, 0);
            CheckCount(WorkStatus.Todo, 1);
            var worker = Assert.Single(GetField<ActiveWorkSnapshot>(view, "aiActiveWork").Workers);
            Assert.Equal(nameof(WorkStatus.Todo), Assert.Single(worker.AssignedTasks).Status);
        });
    }

    [Fact]
    public async Task QuickLinkSystem_RefusedLink_ShowsAnInlineError_AndKeepsTheProjectPage()
    {
        using var sqlFactory = new SqliteTestFactory();
        int projectId;
        await using (var db = await sqlFactory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Quick link" };
            db.Add(new Feature { Name = "F1", Project = project });
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var services = CreateProjectViewServices(sqlFactory, sqlFactory);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(
                typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);
            Assert.Null(GetField<string?>(view, "loadError"));

            // "Link System" on a discovered slug the validator refuses (it holds a control character).
            await Assert.IsAssignableFrom<Task>(
                InvokeMethod(view, "HandleQuickLinkSystemAsync", ("http://127.0.0.1:5173", "bad\u0001slug")));

            // loadError replaces the whole page; a refused link must stay an inline message instead.
            Assert.Null(GetField<string?>(view, "loadError"));
            Assert.Contains("control characters", GetField<string?>(view, "quickLinkError"));
        });

        await using var verify = await sqlFactory.CreateDbContextAsync();
        var stored = await verify.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId);
        Assert.Null(stored.SystemMapSlug);
        Assert.Null(stored.SystemMapStudioUrl);
    }

    [Fact]
    public async Task QuickLinkSystem_ValidLink_SavesTheProject_AndAuditsTheLinkBeforeAndAfter()
    {
        using var sqlFactory = new SqliteTestFactory();
        int projectId;
        await using (var db = await sqlFactory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Quick link" };
            db.Add(new Feature { Name = "F1", Project = project });
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var services = CreateProjectViewServices(sqlFactory, sqlFactory);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(
                typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = projectId }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);

            // "Link System" on a workspace the discovery list offered; the Studio URL keeps its trailing slash.
            await Assert.IsAssignableFrom<Task>(
                InvokeMethod(view, "HandleQuickLinkSystemAsync", ("http://127.0.0.1:5173/", "demo-sys")));

            Assert.Null(GetField<string?>(view, "quickLinkError"));
            Assert.Null(GetField<string?>(view, "loadError"));
        });

        await using var verify = await sqlFactory.CreateDbContextAsync();
        var stored = await verify.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId);
        Assert.Equal("http://127.0.0.1:5173", stored.SystemMapStudioUrl);
        Assert.Equal("demo-sys", stored.SystemMapSlug);

        var audit = Assert.Single(await verify.ActivityEvents.AsNoTracking()
            .Where(e => e.EntityType == "Project" && e.EntityId == projectId)
            .ToListAsync());
        Assert.Equal("ProjectUpdated", audit.EventType);
        Assert.Equal("User", audit.Actor);
        Assert.Equal(projectId, audit.ProjectId);
        using var before = JsonDocument.Parse(audit.BeforeJson!);
        using var after = JsonDocument.Parse(audit.AfterJson!);
        Assert.Equal(JsonValueKind.Null, before.RootElement.GetProperty("systemMapStudioUrl").ValueKind);
        Assert.Equal(JsonValueKind.Null, before.RootElement.GetProperty("systemMapSlug").ValueKind);
        Assert.Equal("http://127.0.0.1:5173", after.RootElement.GetProperty("systemMapStudioUrl").GetString());
        Assert.Equal("demo-sys", after.RootElement.GetProperty("systemMapSlug").GetString());
    }

    [Fact]
    public async Task ClassicBoardIsDefaultAndReturnsWhenPreviewIsDisabled()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var project = new Project { Name = "Preview test" };
        var task = new TaskItem
        {
            Name = "Finished", Feature = new Feature { Name = "Feature", Project = project }, Status = WorkStatus.Done
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();
        await using var services = CreateProjectViewServices(factory, factory,
            navUri: $"http://localhost/project/{project.Id}?label=unmatched");
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = project.Id }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);
            void CheckClassic()
            {
                var html = output.ToHtmlString();
                Assert.Contains("Try the new board (preview)", html);
                Assert.Contains($"board-card-{task.Id}-select-checkbox", html);
                Assert.DoesNotContain("board-column-Done-collapse-toggle", html);
                Assert.DoesNotContain("kanban-board-shell task-board", html);
                Assert.DoesNotContain("Board density", html);
                Assert.DoesNotContain("board-select", html);
                Assert.DoesNotContain("board-filter-label", html);
            }

            CheckClassic();
            var toggle = EventCallback.Factory.Create<bool>(view, enabled =>
                Assert.IsAssignableFrom<Task>(InvokeMethod(view, "SetBoardPreviewAsync", enabled)));
            await toggle.InvokeAsync(true);
            var preview = output.ToHtmlString();
            Assert.Contains("kanban-board-shell task-board", preview);
            Assert.Contains("kanban-column-collapsed", preview);
            Assert.Contains("Board density", preview);
            Assert.Contains("board-select", preview);
            Assert.Contains("board-filter-label", preview);
            await toggle.InvokeAsync(false);
            CheckClassic();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BulkSendReloadsOnceAndRetriesOnlyThePromptedCard(bool mixed)
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Feature", Project = new Project { Name = "Board" } };
        var cards = new[] { "First", "Second", "Third" }
            .Select(name => new TaskItem { Name = name, Feature = feature, Status = WorkStatus.Todo }).ToArray();
        db.AddRange(cards);
        await db.SaveChangesAsync();
        var ids = cards.Select(c => c.Id).ToArray();
        await using var services = CreateProjectViewServices(factory, factory);
        var pipeline = services.GetRequiredService<FleetHandoffPipelineService>();
        foreach (var id in ids.Where(id => !mixed || id != ids[1]))
            await pipeline.SaveBriefAsync(id, new("Goal", "Files", "Test", "Done", "owner"));
        if (mixed)
        {
            // Refuse only the third insert, leaving the card visible for a retry.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER refuse_third BEFORE INSERT ON FleetWorkQueueItems
                WHEN NEW.TaskId = (SELECT Id FROM Tasks WHERE Name = 'Third')
                BEGIN SELECT RAISE(ABORT, 'Refused'); END;
                """);
        }

        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = feature.Project.Id }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);
            SetField(view, "boardPreview", true);
            var selected = GetField<HashSet<int>>(view, "selectedCardIds");
            selected.UnionWith(ids);
            var reloads = 0;
            services.GetRequiredService<FleetWorkQueueStore>().OnReconcileProject = _ => reloads++;
            await (Task)InvokeMethod(view, "QueueSelectedForFleetAsync")!;
            Assert.Equal(1, reloads);
            var errors = GetField<Dictionary<int, string>>(view, "bulkErrors");
            int[] Queued() => db.FleetWorkQueueItems.OrderBy(i => i.Position).Select(i => i.TaskId).ToArray();
            if (!mixed)
            {
                Assert.Equal(ids, Queued());
                Assert.Empty(selected);
                Assert.Empty(errors);
                return;
            }

            Assert.Equal([ids[0]], Queued());
            Assert.True(selected.SetEquals(ids[1..]));
            Assert.Equal(ids[1], GetField<int?>(view, "briefPromptTaskId"));
            Assert.Equal(2, errors.Count);
            Assert.Contains("Brief required", errors[ids[1]]);
            Assert.Contains("saving", errors[ids[2]], StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"Brief required for card #{ids[1]}", output.ToHtmlString());
            foreach (var field in new[] { "briefGoal", "briefFiles", "briefTest", "briefDoneWhen" })
                SetField(view, field, field);
            await (Task)InvokeMethod(view, "SaveBriefPromptAsync")!;
            Assert.Equal(ids[..2], Queued());
            Assert.Equal("briefGoal", (await pipeline.GetBriefBundleAsync(ids[1])).Brief!.Goal);
            Assert.Equal(ids[2], Assert.Single(selected));
            Assert.Equal(ids[2], Assert.Single(errors).Key);
            Assert.Null(GetField<int?>(view, "briefPromptTaskId"));
            Assert.Contains($"Card #{ids[2]}", output.ToHtmlString());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedSelectionDisablesFleetSendUntilActiveCardIsDeselected(bool preview)
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Feature", Project = new Project { Name = "Board" } };
        var idle = new TaskItem { Name = "Idle", Feature = feature, Status = WorkStatus.Todo };
        var active = new TaskItem { Name = "QA", Feature = feature, Status = WorkStatus.Review };
        db.AddRange(idle, active);
        await db.SaveChangesAsync();
        db.FleetCardPipelines.Add(new() { TaskId = active.Id, ProjectId = feature.ProjectId, Stage = "qa" });
        await db.SaveChangesAsync();
        await using var services = CreateProjectViewServices(factory, factory);
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = feature.ProjectId }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);
            SetField(view, "boardPreview", preview);
            SetField(view, "selectMode", true);
            var toggle = EventCallback.Factory.Create<TaskItem>(view, card =>
                (Task)InvokeMethod(view, "ToggleCardSelection", (card, false))!);
            string Button() => output.ToHtmlString().Split("board-queue-n-for-fleet")[1].Split('>')[0];
            await toggle.InvokeAsync(idle);
            Assert.DoesNotContain("disabled", Button());
            await toggle.InvokeAsync(active);
            Assert.Contains("disabled", Button());
            Assert.Contains("aria-describedby=\"fleet-selection-reason\"", Button());
            Assert.Contains("id=\"fleet-selection-reason\" role=\"status\">Deselect cards already in Fleet before sending this selection.</span>",
                output.ToHtmlString());
            await toggle.InvokeAsync(active);
            Assert.DoesNotContain("disabled", Button());
            Assert.DoesNotContain("fleet-selection-reason", output.ToHtmlString());
        });
    }

    [Fact]
    public async Task ChangingProjectClearsFleetCardSelection()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var first = new Project { Name = "Project A" };
        var second = new Project { Name = "Project B" };
        var firstTask = new TaskItem
        {
            Name = "Queue me", Feature = new Feature { Name = "A", Project = first }, Status = WorkStatus.Todo
        };
        var secondTask = new TaskItem
        {
            Name = "Other board", Feature = new Feature { Name = "B", Project = second }, Status = WorkStatus.Todo
        };
        var remaining = new TaskItem { Name = "Remaining", Feature = firstTask.Feature };
        db.AddRange(first, second, firstTask, secondTask, remaining);
        await db.SaveChangesAsync();

        var deferred = new DeferredDbFactory(factory);
        await using var services = CreateProjectViewServices(factory, deferred);
        var pipeline = services.GetRequiredService<FleetHandoffPipelineService>();
        foreach (var id in new[] { firstTask.Id, remaining.Id })
            await pipeline.SaveBriefAsync(id, new("Goal", "Files", "Test", "Done", "owner"));
        await using var renderer = new ProjectViewRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = renderer.BeginRenderingComponent(typeof(ProjectView),
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ProjectView.Id)] = first.Id }));
            await output.QuiescenceTask;
            var view = Assert.IsType<ProjectView>(renderer.View);
            InvokeMethod(view, "ToggleCardSelection", (firstTask, false));
            Assert.Contains(firstTask.Id, GetField<HashSet<int>>(view, "selectedCardIds"));
            Assert.Equal(firstTask.Id, GetField<int?>(view, "lastSelectedCardId"));

            SetField(view, "boardPreview", true);
            GetField<HashSet<int>>(view, "selectedCardIds").Add(remaining.Id);
            var pending = deferred.DeferNextCreate();
            var send = (Task)InvokeMethod(view, "QueueSelectedForFleetAsync")!;
            Assert.False(send.IsCompleted);
            await view.SetParametersAsync(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(ProjectView.Id)] = second.Id }));
            pending.SetResult(factory.CreateDbContext());
            await send;
            Assert.Empty(await db.FleetWorkQueueItems.ToListAsync());
            Assert.False(GetField<bool>(view, "bulkBusy"));
            Assert.Empty(GetField<HashSet<int>>(view, "selectedCardIds"));
            Assert.Null(GetField<int?>(view, "lastSelectedCardId"));
        });
    }

    // TaskDetailPanel renders the file viewer (KF-42), which injects IFileViewerService: hence the
    // docs-asset storage and AddFileViewer registrations below.
    private static ServiceProvider CreateProjectViewServices(
        SqliteTestFactory sqlFactory,
        IDbContextFactory<AppDbContext> deferredFactory,
        IJSRuntime? jsRuntime = null,
        string? navUri = null) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton<IDbContextFactory<AppDbContext>>(deferredFactory)
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new WorkflowOptions())
            .AddScoped<WorkspaceService>()
            .AddScoped<IWorkspaceService>(sp => sp.GetRequiredService<WorkspaceService>())
            .AddSingleton<NavigationManager>(new TestNavigationManager(navUri))
            .AddSupplyValueFromQueryProvider()
            .AddSingleton<IJSRuntime>(jsRuntime ?? new NoopJsRuntime())
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .AddSingleton<ITaskService>(_ => new TaskService(sqlFactory))
            .AddSingleton(new FleetWorkerOptions())
            .AddSingleton<FleetHeartbeatStore>()
            .AddSingleton<WorkerLeaseService>()
            .AddSingleton(_ => new TaskAttachmentStorage(Path.Combine(Path.GetTempPath(), "kf-outline-cancel-tests")))
            .AddSingleton<ITaskResourceService>(sp => new TaskResourceService(sqlFactory, sp.GetRequiredService<TaskAttachmentStorage>()))
            .AddSingleton<FleetAssignmentStore>()
            .AddSingleton<FleetProjectMemoryStore>()
            .AddSingleton<FleetHandoffStore>()
            .AddSingleton<FleetLeaseStore>()
            .AddSingleton<FleetWorkPreviewStore>()
            .AddSingleton<FleetAssignService>()
            .AddSingleton<FleetHeartbeatStore>()
            .AddSingleton<FleetWorkQueueStore>()
            .AddSingleton<FleetWorkQueueService>()
            .AddSingleton<FleetCardStatusService>()
            .AddSingleton<FleetCardEventStore>()
            .AddSingleton<CardFinishLabels>()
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
            .AddSingleton(_ => new ProjectDocAssetStorage(Path.Combine(Path.GetTempPath(), "kf-outline-cancel-tests")))
            .AddFileViewer(new FileViewerOptions(Path.Combine(Path.GetTempPath(), "kf-outline-cancel-tests", "viewer-cache"), SofficePath: "off"))
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<SystemMapLoader>()
            .AddSingleton<ProjectPlanReportBuilder>()
            .AddSingleton<IHeadlessPdfRenderer, HeadlessBrowserPdfRenderer>()
            .AddScoped<ProjectPlanExportService>()
            // KF-37, KF-43: the project settings modal holds the Email accounts panel.
            .AddMailServices(new MailStorage(Path.Combine(Path.GetTempPath(), "kf-outline-cancel-tests")),
                new MailCredentialProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()),
                new GoogleMailOptions(null, null, null), new MicrosoftMailOptions(null, null, MicrosoftMailOptions.DefaultTenant, null),
                MailSyncOptions.Default with { BackgroundEnabled = false })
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
        public TestNavigationManager(string? uri = null) => Initialize("http://localhost/", uri ?? "http://localhost/project/1");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }

    private sealed class BlockingJsRuntime : IJSRuntime
    {
        private string? deferredIdentifier;
        private DeferredJsCall? pending;

        public DeferredJsCall DeferIdentifier(string identifier)
        {
            deferredIdentifier = identifier;
            pending = new DeferredJsCall();
            return pending;
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (deferredIdentifier == identifier && pending is { } call)
            {
                deferredIdentifier = null;
                pending = null;
                call.Started.TrySetResult();
                await call.Gate.Task.WaitAsync(cancellationToken);
            }
            return default!;
        }

        public sealed class DeferredJsCall
        {
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public void Release() => Gate.TrySetResult();
        }
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class DummyProjectSyncService : IProjectSyncService
    {
        public Task<ProjectSyncResult> SyncProjectAsync(int projectId, string actor = "sync", CancellationToken ct = default) =>
            Task.FromResult(new ProjectSyncResult(
                projectId,
                ProjectSyncProvider.None,
                ProjectSyncDirection.LocalOnly,
                true,
                0,
                0,
                0,
                0,
                0,
                "ok",
                DateTime.UtcNow));
        public Task<int> SyncDueProjectsAsync(CancellationToken ct = default) => Task.FromResult(0);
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
        public string? LastIdentifier { get; private set; }
        public int DisposeCount { get; private set; }
        public bool WaitForCancellation { get; init; }
        public string? WaitForCancellationIdentifier { get; init; }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Contains(identifier, new[] { "revealSelection", "bindBoardLink", "unbindBoardLink" });
            LastIdentifier = identifier;
            Token = cancellationToken;
            if (WaitForCancellation && (WaitForCancellationIdentifier is null || WaitForCancellationIdentifier == identifier))
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return default!;
        }
        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }
}
