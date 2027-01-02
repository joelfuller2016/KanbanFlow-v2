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

public sealed class CardFinishLabelsTests
{
    [Theory]
    [InlineData(true, ProjectFinishPresentation.FinishesWhenMerged)]
    [InlineData(false, ProjectFinishPresentation.NeedsDeployApproval)]
    public void FinishRuleLabel_UsesPlainWordsForBothProjectSettings(bool mergedIsEnough, string expected)
    {
        Assert.Equal(expected, ProjectFinishPresentation.FinishRuleLabel(mergedIsEnough));
        Assert.Equal(expected, ProjectFinishPresentation.VisibleFinishRuleLabel(usesFleet: true, mergedIsEnough));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FinishRuleLabel_HidesOnAProjectThatDoesNotUseTheFleet(bool mergedIsEnough)
    {
        Assert.Null(ProjectFinishPresentation.VisibleFinishRuleLabel(usesFleet: false, mergedIsEnough));
    }

    [Fact]
    public async Task ProjectUsesFleet_FollowsTheFleetUiAssignmentRule()
    {
        using var factory = new SqliteFileTestFactory();
        int fleetProjectId;
        int idleProjectId;
        int disabledProjectId;
        int zeroLaneProjectId;
        await using (var db = factory.CreateDbContext())
        {
            var fleet = new Project { Name = "GSD", ReadinessPolicy = ReadinessPolicy.Off };
            var idle = new Project { Name = "Reading List Counter", ReadinessPolicy = ReadinessPolicy.Off };
            var disabled = new Project { Name = "Disabled assignment", ReadinessPolicy = ReadinessPolicy.Off };
            var zeroLane = new Project { Name = "Zero lanes", ReadinessPolicy = ReadinessPolicy.Off };
            db.Projects.AddRange(fleet, idle, disabled, zeroLane);
            await db.SaveChangesAsync();
            fleetProjectId = fleet.Id;
            idleProjectId = idle.Id;
            disabledProjectId = disabled.Id;
            zeroLaneProjectId = zeroLane.Id;
        }

        var store = new FleetAssignmentStore(factory);
        await store.UpsertAsync(new("pc:Birch", fleetProjectId, 2, 1, ["Claude", "Codex"], true));
        await store.UpsertAsync(new("pc:Birch", disabledProjectId, 1, 1, ["Claude"], false));
        await store.UpsertAsync(new("pc:Cedar", zeroLaneProjectId, 0, 1, ["Claude"], true));

        Assert.True(FleetMapModel.ProjectUsesFleet(await store.ListAsync(fleetProjectId), fleetProjectId));
        Assert.False(FleetMapModel.ProjectUsesFleet(await store.ListAsync(idleProjectId), idleProjectId));
        Assert.False(FleetMapModel.ProjectUsesFleet(await store.ListAsync(disabledProjectId), disabledProjectId));
        Assert.False(FleetMapModel.ProjectUsesFleet(await store.ListAsync(zeroLaneProjectId), zeroLaneProjectId));
        Assert.Equal(ProjectFinishPresentation.NeedsDeployApproval,
            ProjectFinishPresentation.VisibleFinishRuleLabel(
                FleetMapModel.ProjectUsesFleet(await store.ListAsync(fleetProjectId), fleetProjectId),
                mergedIsEnough: false));
        Assert.Equal(ProjectFinishPresentation.FinishesWhenMerged,
            ProjectFinishPresentation.VisibleFinishRuleLabel(usesFleet: true, mergedIsEnough: true));
        Assert.Null(ProjectFinishPresentation.VisibleFinishRuleLabel(
            FleetMapModel.ProjectUsesFleet(await store.ListAsync(idleProjectId), idleProjectId),
            mergedIsEnough: false));
    }

    [Fact]
    public async Task DoneCardWithMergedPipelineShowsPrNumber()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedCardAsync(factory, "merged", "https://github.com/owner/repo/pull/1829");

        Assert.Equal("PR #1829 merged", await MergedLabelAsync(factory, taskId));
        Assert.Equal("PR #1829 merged", (await MergedLabelsAsync(factory, taskId))[taskId]);
        await AssertAgreesWithCardPanelAsync(factory, taskId, "PR #1829 · merged", expectMergedLabel: true);
    }

    [Fact]
    public async Task DoneCardWithoutMergeEvidenceHasNoMergedLabel()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedCardAsync(factory, "open", "https://github.com/owner/repo/pull/1829");

        Assert.Null(await MergedLabelAsync(factory, taskId));
        Assert.Empty(await MergedLabelsAsync(factory, taskId));
        await AssertAgreesWithCardPanelAsync(factory, taskId, "PR #1829 · open", expectMergedLabel: false);
    }

    [Fact]
    public async Task OpenCardDoesNotShowMergedLabelEvenWhenPipelineSaysMerged()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedCardAsync(factory, "merged", "https://github.com/owner/repo/pull/41", WorkStatus.Review);

        Assert.Null(await FleetCardPull.MergedLabelAsync(factory, cache: null, taskId, WorkStatus.Review));
    }

    [Fact]
    public async Task MergedEventSuppliesTheLabelWhenPipelineStateWasNotStored()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedCardAsync(factory, state: null, url: "https://github.com/owner/repo/pull/77");
        await using (var db = factory.CreateDbContext())
        {
            db.FleetCardEvents.Add(new FleetCardEvent
            {
                TaskId = taskId,
                Kind = FleetCardEventKinds.Merged,
                Actor = "github-sync",
                Message = "PR #77 merged at abc.",
                Detail = "https://github.com/owner/repo/pull/77"
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal("PR #77 merged", await MergedLabelAsync(factory, taskId));
        await AssertAgreesWithCardPanelAsync(factory, taskId, "PR #77 · merged", expectMergedLabel: true);
    }

    [Fact]
    public async Task ClosedPullDoesNotShowMergedLabel()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedCardAsync(factory, "closed", "https://github.com/owner/repo/pull/9");

        Assert.Null(await MergedLabelAsync(factory, taskId));
        await AssertAgreesWithCardPanelAsync(factory, taskId, "PR #9 · closed", expectMergedLabel: false);
    }

    [Fact]
    public async Task PacketUrlWinsOverADifferentPipelineUrlTheSameWayTheCardPanelDoes()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedCardAsync(factory, "merged", "https://github.com/owner/repo/pull/10");
        await using (var db = factory.CreateDbContext())
        {
            db.FleetTaskHandoffs.Add(new FleetTaskHandoff
            {
                TaskId = taskId,
                AgentName = "agent",
                Summary = "Packet",
                Packet = true,
                PrUrl = "https://github.com/owner/repo/pull/22",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        Assert.Null(await MergedLabelAsync(factory, taskId));
        await AssertAgreesWithCardPanelAsync(factory, taskId, "PR #22 · state not synced yet", expectMergedLabel: false);
    }

    [Fact]
    public void BoardCardPanelAndSettingsMarkupShowFinishRuleAndMergedLabel()
    {
        Assert.Contains("board-finish-rule", RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.razor"));
        Assert.Contains("VisibleFinishRuleLabel(projectUsesFleet, project.FleetMergedIsEnough)", RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.razor"));
        Assert.Contains("task-detail-finish-rule-pill", RepositorySource.Read("src/KanbanFlow/Components/Shared/TaskDetailPanel.razor"));
        Assert.Contains("VisibleFinishRuleLabel(ProjectUsesFleet, Project.FleetMergedIsEnough)", RepositorySource.Read("src/KanbanFlow/Components/Shared/TaskDetailPanel.razor"));
        Assert.Contains("task-detail-pr-merged-pill", RepositorySource.Read("src/KanbanFlow/Components/Shared/TaskDetailPanel.razor"));
        Assert.Contains("board-card-@Task.Id-pr-merged", RepositorySource.Read("src/KanbanFlow/Components/Shared/KanbanCard.razor"));
        Assert.Contains("home-project-finish-rule", RepositorySource.Read("src/KanbanFlow/Components/Pages/Home.razor"));
        Assert.Contains("VisibleFinishRuleLabel(editingProject.UsesFleet, editingProject.FleetMergedIsEnough)", RepositorySource.Read("src/KanbanFlow/Components/Pages/Home.razor"));
        Assert.Contains("edit-project-finish-rule", RepositorySource.Read("src/KanbanFlow/Components/Shared/EditItemModal.razor"));
        Assert.Contains("VisibleFinishRuleLabel(InitialUsesFleet, InitialMergedIsEnough)", RepositorySource.Read("src/KanbanFlow/Components/Shared/EditItemModal.razor"));
        Assert.Contains("FleetMapModel.ProjectUsesFleet", RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.razor"));
        Assert.Contains("FleetMapModel.ProjectUsesFleet", RepositorySource.Read("src/KanbanFlow/Components/Pages/Home.razor"));
        Assert.Contains(ProjectFinishPresentation.FinishesWhenMerged, RepositorySource.Read("docs/help/library-no-deploy-path.md"));
        Assert.Contains(ProjectFinishPresentation.NeedsDeployApproval, RepositorySource.Read("docs/help/web-app-deploy-path.md"));
        Assert.Contains("fleet-enabled", RepositorySource.Read("docs/help/read-board.md"));
        Assert.Contains("hide the label", RepositorySource.Read("docs/fleet-api.md"));
        Assert.DoesNotContain("CardFinishLabels", RepositorySource.Read("src/KanbanFlow/Program.cs"));
        Assert.Contains("FleetDecision.LinkedPullUrl", RepositorySource.Read("src/KanbanFlow/Services/FleetCardPull.cs"));
        Assert.Contains("FleetDecision.LinkedPullState", RepositorySource.Read("src/KanbanFlow/Services/FleetCardPull.cs"));
    }

    [Theory]
    [InlineData(true, true, ProjectFinishPresentation.FinishesWhenMerged)]
    [InlineData(true, false, ProjectFinishPresentation.NeedsDeployApproval)]
    [InlineData(false, true, null)]
    [InlineData(false, false, null)]
    public async Task CardPanelShowsFinishRuleOnlyForAFleetProject(
        bool usesFleet, bool mergedIsEnough, string? expected)
    {
        using var factory = new SqliteFileTestFactory();
        int taskId;
        Project project;
        await using (var db = factory.CreateDbContext())
        {
            project = new Project
            {
                Name = usesFleet ? "GSD" : "Reading List Counter",
                ReadinessPolicy = ReadinessPolicy.Off,
                FleetMergedIsEnough = mergedIsEnough
            };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem { Name = "Count unread books", Feature = feature, Status = WorkStatus.Todo };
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

        var html = await RenderTaskDetailAsync(factory, loaded, project, usesFleet);
        if (expected is null)
        {
            Assert.DoesNotContain("task-detail-finish-rule-pill", html);
            Assert.DoesNotContain(ProjectFinishPresentation.FinishesWhenMerged, html);
            Assert.DoesNotContain(ProjectFinishPresentation.NeedsDeployApproval, html);
        }
        else
        {
            Assert.Contains("data-testid=\"task-detail-finish-rule-pill\"", html);
            Assert.Contains(expected, html);
        }
    }

    [Fact]
    public async Task DoneBoardCardRendersMergedPullChip()
    {
        using var factory = new SqliteFileTestFactory();
        var task = new TaskItem
        {
            Id = 1829,
            Name = "Phase-2",
            Status = WorkStatus.Done,
            CompletedAt = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc),
            Feature = new Feature { Name = "Work", Project = new Project { Name = "GSD", FleetMergedIsEnough = true } }
        };

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory)
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var rendered = await renderer.Dispatcher.InvokeAsync(() =>
            renderer.RenderComponentAsync<KanbanCard>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(KanbanCard.Task)] = task,
                    [nameof(KanbanCard.MergedPullLabel)] = "PR #1829 merged"
                })));
        var html = await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
        Assert.Contains("data-testid=\"board-card-1829-pr-merged\"", html);
        Assert.Contains("PR #1829 merged", html);
        Assert.DoesNotContain("Needs deploy approval", html);
    }

    private static async Task<string> RenderTaskDetailAsync(
        SqliteFileTestFactory factory, TaskItem task, Project project, bool usesFleet)
    {
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-finish-rule-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        await using var services = new ServiceCollection()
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
            .AddScoped<FleetHandoffPipelineService>()
            .AddScoped<WorkerActionService>()
            .AddScoped<FleetPhaseEventStore>()
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .AddScoped<FleetRoutingService>()
            .AddScoped<FleetCardActivityStore>()
            .AddSingleton<IFileViewerService, UnusedFileViewerService>()
            .AddSingleton<IMarkdownRenderer, MarkdownRenderer>()
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var rendered = await renderer.Dispatcher.InvokeAsync(() =>
            renderer.RenderComponentAsync<TaskDetailPanel>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(TaskDetailPanel.Task)] = task,
                    [nameof(TaskDetailPanel.Project)] = project,
                    [nameof(TaskDetailPanel.ProjectUsesFleet)] = usesFleet,
                    [nameof(TaskDetailPanel.IsOpen)] = true
                })));
        return await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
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

    private static Task<string?> MergedLabelAsync(SqliteFileTestFactory factory, int taskId) =>
        FleetCardPull.MergedLabelAsync(factory, cache: null, taskId, WorkStatus.Done);

    private static Task<IReadOnlyDictionary<int, string>> MergedLabelsAsync(SqliteFileTestFactory factory, int taskId) =>
        FleetCardPull.MergedLabelsAsync(factory, cache: null, [taskId]);

    // The card panel reads FleetDecision for in-flight cards. Reopen the same pipeline
    // long enough to capture that label, then restore Done so the merged chip is judged
    // against the same URL and state.
    private static async Task AssertAgreesWithCardPanelAsync(
        SqliteFileTestFactory factory, int taskId, string expectedPanelLabel, bool expectMergedLabel)
    {
        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        var pipeline = await db.FleetCardPipelines.SingleAsync(p => p.TaskId == taskId);
        var doneStatus = task.Status;
        var doneStage = pipeline.Stage;
        task.Status = WorkStatus.Review;
        pipeline.Stage = "review";
        await db.SaveChangesAsync();

        var decision = (await FleetDecision.ReadAsync(db, cache: null, CancellationToken.None, taskId))[taskId];
        Assert.Equal(expectedPanelLabel, decision.PrLabel);

        task.Status = doneStatus;
        pipeline.Stage = doneStage;
        await db.SaveChangesAsync();

        var merged = await MergedLabelAsync(factory, taskId);
        if (expectMergedLabel)
            Assert.Equal(ProjectFinishPresentation.MergedPullLabel(
                int.Parse(expectedPanelLabel.Split('#')[1].Split(' ')[0])), merged);
        else
            Assert.Null(merged);
    }

    private static async Task<int> SeedCardAsync(
        SqliteFileTestFactory factory, string? state, string url, WorkStatus status = WorkStatus.Done)
    {
        await using var db = factory.CreateDbContext();
        var project = new Project { Name = "GSD", ReadinessPolicy = ReadinessPolicy.Off, FleetMergedIsEnough = true };
        var feature = new Feature { Name = "Work", Project = project };
        var task = new TaskItem { Name = "Library card", Feature = feature, Status = status };
        db.AddRange(project, feature, task);
        await db.SaveChangesAsync();
        db.FleetCardPipelines.Add(new FleetCardPipeline
        {
            TaskId = task.Id,
            ProjectId = project.Id,
            Stage = status == WorkStatus.Done ? "done" : "review",
            GitHubPrUrl = url,
            GitHubPrState = state
        });
        await db.SaveChangesAsync();
        return task.Id;
    }
}
