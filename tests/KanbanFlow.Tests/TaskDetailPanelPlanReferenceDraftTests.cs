using System.Reflection;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

/// <summary>
/// Acceptance-criterion plan-reference drafts in the task panel.
///
/// ProjectView reloads the selected task after a mutation (for example ticking a check) and hands
/// the panel a new instance with the same id. A draft the user has not edited must follow that
/// reload; otherwise focusing and leaving the input writes the stale cached reference over a newer
/// one another client saved. A draft the user is editing must survive the reload.
///
/// There is no rendered component-event harness in this project, so these tests drive the real
/// panel handlers that the lifecycle (<c>SyncCriterionPlanRefDrafts</c>, run on every parameter
/// set) and the input's oninput/onblur bindings call, against the real service and database.
/// </summary>
public sealed class TaskDetailPanelPlanReferenceDraftTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task Reload_RefreshesUntouchedDraft_SoLeavingTheInputKeepsTheNewerReference()
    {
        using var factory = new SqliteTestFactory();
        var (taskId, criterionId) = await SeedAsync(factory, "AC-1");
        var service = new TaskService(factory);
        await using var panel = CreatePanel(service);

        Show(panel, await LoadAsync(factory, taskId));
        Assert.Equal("AC-1", DraftOf(panel, criterionId));

        // Another client changes the reference while this panel stays open.
        await service.UpdateAcceptanceCriterionAsync(taskId, criterionId, planReference: "AC-2", actor: "Other");
        var reloaded = await LoadAsync(factory, taskId);
        Show(panel, reloaded);
        Assert.Equal("AC-2", DraftOf(panel, criterionId));

        // Focus and leave the input without typing.
        await LeaveInputAsync(panel, reloaded.AcceptanceCriteria.Single());

        Assert.Equal("AC-2", await StoredReferenceAsync(factory, criterionId));
    }

    [Fact]
    public async Task Reload_KeepsADraftTheUserIsEditing_ThenFollowsReloadsOnceItIsSaved()
    {
        using var factory = new SqliteTestFactory();
        var (taskId, criterionId) = await SeedAsync(factory, "AC-1");
        var service = new TaskService(factory);
        await using var panel = CreatePanel(service);

        Show(panel, await LoadAsync(factory, taskId));
        Type(panel, criterionId, "AC-3");

        await service.UpdateAcceptanceCriterionAsync(taskId, criterionId, planReference: "AC-2", actor: "Other");
        var reloaded = await LoadAsync(factory, taskId);
        Show(panel, reloaded);
        Assert.Equal("AC-3", DraftOf(panel, criterionId));

        await LeaveInputAsync(panel, reloaded.AcceptanceCriteria.Single());
        Assert.Equal("AC-3", await StoredReferenceAsync(factory, criterionId));

        // Once saved, the draft is clean again and follows the next change made elsewhere.
        await service.UpdateAcceptanceCriterionAsync(taskId, criterionId, planReference: "AC-4", actor: "Other");
        Show(panel, await LoadAsync(factory, taskId));
        Assert.Equal("AC-4", DraftOf(panel, criterionId));
    }

    private static async Task<(int TaskId, int CriterionId)> SeedAsync(SqliteTestFactory factory, string planReference)
    {
        await using var db = factory.CreateDbContext();
        var task = new TaskItem
        {
            Name = "Plan reference drafts",
            Feature = new Feature { Name = "Feature", Project = new Project { Name = "Project" } },
            Status = WorkStatus.Todo,
            Priority = TaskPriority.Medium
        };
        var criterion = new AcceptanceCriterion { Text = "The check", SortOrder = 0, PlanReference = planReference };
        task.AcceptanceCriteria.Add(criterion);
        db.Tasks.Add(task);
        await db.SaveChangesAsync();
        return (task.Id, criterion.Id);
    }

    private static async Task<TaskItem> LoadAsync(SqliteTestFactory factory, int taskId)
    {
        await using var db = factory.CreateDbContext();
        return await db.Tasks.AsNoTracking().Include(t => t.AcceptanceCriteria).SingleAsync(t => t.Id == taskId);
    }

    private static async Task<string?> StoredReferenceAsync(SqliteTestFactory factory, int criterionId)
    {
        await using var db = factory.CreateDbContext();
        return (await db.AcceptanceCriteria.AsNoTracking().SingleAsync(c => c.Id == criterionId)).PlanReference;
    }

    private static TaskDetailPanel CreatePanel(ITaskService service)
    {
        var panel = new TaskDetailPanel();
        var serviceProperty = typeof(TaskDetailPanel).GetProperty("TaskSvc", Private);
        Assert.NotNull(serviceProperty);
        serviceProperty.SetValue(panel, service);
        return panel;
    }

    // A parameter set with a (re)loaded task, followed by the draft sync the lifecycle runs on every set.
    private static void Show(TaskDetailPanel panel, TaskItem task)
    {
        ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(TaskDetailPanel.Task)] = task })
            .SetParameterProperties(panel);
        Invoke(panel, "SyncCriterionPlanRefDrafts");
    }

    private static void Type(TaskDetailPanel panel, int criterionId, string value) =>
        Invoke(panel, "SetCriterionPlanRefDraft", criterionId, value);

    private static string DraftOf(TaskDetailPanel panel, int criterionId) =>
        Assert.IsType<string>(Invoke(panel, "GetCriterionPlanRefDraft", panel.Task!.AcceptanceCriteria.Single(c => c.Id == criterionId)));

    private static Task LeaveInputAsync(TaskDetailPanel panel, AcceptanceCriterion criterion) =>
        Assert.IsAssignableFrom<Task>(Invoke(panel, "SaveCriterionPlanReferenceAsync", criterion));

    private static object? Invoke(TaskDetailPanel panel, string method, params object?[] args)
    {
        var info = typeof(TaskDetailPanel).GetMethod(method, Private);
        Assert.NotNull(info);
        return info.Invoke(panel, args);
    }
}
