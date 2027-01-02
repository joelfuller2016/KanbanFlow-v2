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

public sealed class CardFinishLabelsTests
{
    [Theory]
    [InlineData(true, ProjectFinishPresentation.FinishesWhenMerged)]
    [InlineData(false, ProjectFinishPresentation.NeedsDeployApproval)]
    public void FinishRuleLabel_UsesPlainWordsForBothProjectSettings(bool mergedIsEnough, string expected)
    {
        Assert.Equal(expected, ProjectFinishPresentation.FinishRuleLabel(mergedIsEnough));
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
        Assert.Contains("FinishRuleLabel(project.FleetMergedIsEnough)", RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.razor"));
        Assert.Contains("task-detail-finish-rule-pill", RepositorySource.Read("src/KanbanFlow/Components/Shared/TaskDetailPanel.razor"));
        Assert.Contains("task-detail-pr-merged-pill", RepositorySource.Read("src/KanbanFlow/Components/Shared/TaskDetailPanel.razor"));
        Assert.Contains("board-card-@Task.Id-pr-merged", RepositorySource.Read("src/KanbanFlow/Components/Shared/KanbanCard.razor"));
        Assert.Contains("home-project-finish-rule", RepositorySource.Read("src/KanbanFlow/Components/Pages/Home.razor"));
        Assert.Contains("edit-project-finish-rule", RepositorySource.Read("src/KanbanFlow/Components/Shared/EditItemModal.razor"));
        Assert.Contains(ProjectFinishPresentation.FinishesWhenMerged, RepositorySource.Read("docs/help/library-no-deploy-path.md"));
        Assert.Contains(ProjectFinishPresentation.NeedsDeployApproval, RepositorySource.Read("docs/help/web-app-deploy-path.md"));
        Assert.DoesNotContain("CardFinishLabels", RepositorySource.Read("src/KanbanFlow/Program.cs"));
        Assert.Contains("FleetDecision.LinkedPullUrl", RepositorySource.Read("src/KanbanFlow/Services/FleetCardPull.cs"));
        Assert.Contains("FleetDecision.LinkedPullState", RepositorySource.Read("src/KanbanFlow/Services/FleetCardPull.cs"));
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
