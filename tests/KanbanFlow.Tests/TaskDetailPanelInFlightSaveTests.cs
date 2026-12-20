using System.Reflection;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

/// <summary>
/// The Impact, Plan and criterion plan-reference inputs stay editable while a save is in flight (only
/// the Plan buttons are disabled), and Blazor keeps handling their input events during the await.
/// Text typed in that window is newer than what was saved, so the save must not replace it.
///
/// Like <see cref="TaskDetailPanelPlanReferenceDraftTests"/>, these drive the panel's real handlers
/// against the real service and database. The service is wrapped so the save can be held open
/// while the test types, which is the only way to reproduce the window deterministically.
/// </summary>
public sealed class TaskDetailPanelInFlightSaveTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task PlanTypedWhileTheSaveIsInFlight_IsKept_AndTheSubmittedPlanIsSaved()
    {
        using var factory = new SqliteTestFactory();
        var taskId = await SeedAsync(factory);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var panel = CreatePanel(HeldTaskService.Wrap(new TaskService(factory), release.Task, nameof(ITaskService.UpdateAsync)));
        Show(panel, await LoadAsync(factory, taskId));

        SetField(panel, "editingPlan", "1. Build (AC-1)");
        var save = Assert.IsAssignableFrom<Task>(Invoke(panel, "SavePlanAsync"));
        Assert.False(save.IsCompleted);

        // The user keeps typing while the save waits on the service.
        SetField(panel, "editingPlan", "1. Build (AC-1)\n2. Verify (AC-2)");
        release.SetResult();
        await save;

        Assert.Equal("1. Build (AC-1)\n2. Verify (AC-2)", GetField(panel, "editingPlan"));
        Assert.Equal("1. Build (AC-1)", (await LoadAsync(factory, taskId)).Plan);
        Assert.Equal("1. Build (AC-1)", panel.Task!.Plan);
    }

    [Fact]
    public async Task PlanSaveWithNoFurtherTyping_ShowsTheSavedPlan()
    {
        using var factory = new SqliteTestFactory();
        var taskId = await SeedAsync(factory);
        await using var panel = CreatePanel(new TaskService(factory));
        Show(panel, await LoadAsync(factory, taskId));

        SetField(panel, "editingPlan", "1. Build (AC-1)");
        await Assert.IsAssignableFrom<Task>(Invoke(panel, "SavePlanAsync"));

        Assert.Equal("1. Build (AC-1)", GetField(panel, "editingPlan"));
        Assert.Equal("1. Build (AC-1)", (await LoadAsync(factory, taskId)).Plan);
    }

    [Fact]
    public async Task ImpactTypedWhileTheSaveIsInFlight_IsKept_AndTheNextSaveStoresIt()
    {
        using var factory = new SqliteTestFactory();
        var taskId = await SeedAsync(factory);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var panel = CreatePanel(HeldTaskService.Wrap(new TaskService(factory), release.Task, nameof(ITaskService.UpdateAsync)));
        Show(panel, await LoadAsync(factory, taskId));

        SetField(panel, "editingImpact", "Agents stop overwriting plans");
        var save = Assert.IsAssignableFrom<Task>(Invoke(panel, "SaveImpactAsync"));
        Assert.False(save.IsCompleted);

        SetField(panel, "editingImpact", "Agents stop overwriting plans; no schema risk");
        release.SetResult();
        await save;

        Assert.Equal("Agents stop overwriting plans; no schema risk", GetField(panel, "editingImpact"));
        Assert.Equal("Agents stop overwriting plans", (await LoadAsync(factory, taskId)).Impact);

        // Leaving the input again saves the newer text.
        await Assert.IsAssignableFrom<Task>(Invoke(panel, "SaveImpactAsync"));
        Assert.Equal("Agents stop overwriting plans; no schema risk", (await LoadAsync(factory, taskId)).Impact);
    }

    [Fact]
    public async Task PlanReferenceTypedWhileTheSaveIsInFlight_IsKept_AndTheNextSaveStoresIt()
    {
        using var factory = new SqliteTestFactory();
        var taskId = await SeedAsync(factory, withCriterion: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var panel = CreatePanel(HeldTaskService.Wrap(
            new TaskService(factory), release.Task, nameof(ITaskService.UpdateAcceptanceCriterionAsync)));
        Show(panel, await LoadAsync(factory, taskId));
        Invoke(panel, "SyncCriterionPlanRefDrafts");
        var criterion = panel.Task!.AcceptanceCriteria.Single();

        Invoke(panel, "SetCriterionPlanRefDraft", criterion.Id, "Step 2");
        var save = Assert.IsAssignableFrom<Task>(Invoke(panel, "SaveCriterionPlanReferenceAsync", criterion));
        Assert.False(save.IsCompleted);

        // Enter saved the reference; the user keeps typing while that save waits on the service.
        Invoke(panel, "SetCriterionPlanRefDraft", criterion.Id, "Step 2b");
        release.SetResult();
        await save;

        Assert.Equal("Step 2b", Invoke(panel, "GetCriterionPlanRefDraft", criterion));
        Assert.Equal("Step 2", (await LoadAsync(factory, taskId)).AcceptanceCriteria.Single().PlanReference);

        // Leaving the input saves the newer text.
        await Assert.IsAssignableFrom<Task>(Invoke(panel, "SaveCriterionPlanReferenceAsync", criterion));
        Assert.Equal("Step 2b", (await LoadAsync(factory, taskId)).AcceptanceCriteria.Single().PlanReference);
    }

    [Fact]
    public async Task NextCriterionTypedWhileAnAddIsInFlight_IsKept_AndOnlyTheSubmittedOneIsAdded()
    {
        using var factory = new SqliteTestFactory();
        var taskId = await SeedAsync(factory);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var panel = CreatePanel(HeldTaskService.Wrap(
            new TaskService(factory), release.Task, nameof(ITaskService.AddAcceptanceCriterionAsync)));
        Show(panel, await LoadAsync(factory, taskId));

        SetField(panel, "newAcceptanceCriterionText", "Saves return 204");
        var add = Assert.IsAssignableFrom<Task>(Invoke(panel, "AddAcceptanceCriterionAsync"));
        Assert.False(add.IsCompleted);

        // Enter added the first criterion; the user starts typing the next one meanwhile.
        SetField(panel, "newAcceptanceCriterionText", "Stale hashes return 409");
        release.SetResult();
        await add;

        Assert.Equal("Stale hashes return 409", GetField(panel, "newAcceptanceCriterionText"));
        Assert.Equal(["Saves return 204"],
            (await LoadAsync(factory, taskId)).AcceptanceCriteria.Select(c => c.Text).ToList());
    }

    [Fact]
    public async Task CriterionAddWithNoFurtherTyping_ClearsTheInput()
    {
        using var factory = new SqliteTestFactory();
        var taskId = await SeedAsync(factory);
        await using var panel = CreatePanel(new TaskService(factory));
        Show(panel, await LoadAsync(factory, taskId));

        SetField(panel, "newAcceptanceCriterionText", "Saves return 204");
        await Assert.IsAssignableFrom<Task>(Invoke(panel, "AddAcceptanceCriterionAsync"));

        Assert.Null(GetField(panel, "newAcceptanceCriterionText"));
        Assert.Single((await LoadAsync(factory, taskId)).AcceptanceCriteria);
    }

    private static async Task<int> SeedAsync(SqliteTestFactory factory, bool withCriterion = false)
    {
        await using var db = factory.CreateDbContext();
        var task = new TaskItem
        {
            Name = "In-flight saves",
            Feature = new Feature { Name = "Feature", Project = new Project { Name = "Project" } },
            Status = WorkStatus.Todo,
            Priority = TaskPriority.Medium
        };
        if (withCriterion)
            task.AcceptanceCriteria.Add(new AcceptanceCriterion { Text = "The check", SortOrder = 0, PlanReference = "AC-1" });
        db.Tasks.Add(task);
        await db.SaveChangesAsync();
        return task.Id;
    }

    private static async Task<TaskItem> LoadAsync(SqliteTestFactory factory, int taskId)
    {
        await using var db = factory.CreateDbContext();
        return await db.Tasks.AsNoTracking().Include(t => t.AcceptanceCriteria).SingleAsync(t => t.Id == taskId);
    }

    private static TaskDetailPanel CreatePanel(ITaskService service)
    {
        var panel = new TaskDetailPanel();
        var serviceProperty = typeof(TaskDetailPanel).GetProperty("TaskSvc", Private);
        Assert.NotNull(serviceProperty);
        serviceProperty.SetValue(panel, service);
        return panel;
    }

    private static void Show(TaskDetailPanel panel, TaskItem task) =>
        ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(TaskDetailPanel.Task)] = task })
            .SetParameterProperties(panel);

    private static void SetField(TaskDetailPanel panel, string name, string? value)
    {
        var field = typeof(TaskDetailPanel).GetField(name, Private);
        Assert.NotNull(field);
        field.SetValue(panel, value);
    }

    private static string? GetField(TaskDetailPanel panel, string name)
    {
        var field = typeof(TaskDetailPanel).GetField(name, Private);
        Assert.NotNull(field);
        return (string?)field.GetValue(panel);
    }

    private static object? Invoke(TaskDetailPanel panel, string method, params object?[] args)
    {
        var info = typeof(TaskDetailPanel).GetMethod(method, Private);
        Assert.NotNull(info);
        return info.Invoke(panel, args);
    }
}

/// <summary>
/// Test double: forwards every call to the real task service, but holds the named method until
/// the given task completes, so a test can act while a save is in flight.
/// </summary>
public class HeldTaskService : DispatchProxy
{
    private ITaskService inner = null!;
    private Task release = Task.CompletedTask;
    private string heldMethod = "";

    public static ITaskService Wrap(ITaskService inner, Task release, string heldMethod)
    {
        var proxy = Create<ITaskService, HeldTaskService>();
        var self = (HeldTaskService)(object)proxy;
        self.inner = inner;
        self.release = release;
        self.heldMethod = heldMethod;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name != heldMethod)
            return targetMethod.Invoke(inner, args);

        // Every held method returns Task<T>: hold it, then hand back the real call's result.
        var resultType = targetMethod.ReturnType.GetGenericArguments().Single();
        return typeof(HeldTaskService)
            .GetMethod(nameof(HeldAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(resultType)
            .Invoke(this, [targetMethod, args]);
    }

    private async Task<T> HeldAsync<T>(MethodInfo method, object?[]? args)
    {
        await release;
        return await (Task<T>)method.Invoke(inner, args)!;
    }
}
