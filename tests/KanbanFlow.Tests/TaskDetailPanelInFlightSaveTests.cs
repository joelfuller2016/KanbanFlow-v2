using System.Reflection;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

/// <summary>
/// The Impact and Plan editors stay editable while a save is in flight (only the Plan buttons are
/// disabled), and Blazor keeps handling the editor's input events during the await. Text typed in
/// that window is newer than what was saved, so the save must not replace it with the saved copy.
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
        await using var panel = CreatePanel(HeldUpdateTaskService.Wrap(new TaskService(factory), release.Task));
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
        await using var panel = CreatePanel(HeldUpdateTaskService.Wrap(new TaskService(factory), release.Task));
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

    private static async Task<int> SeedAsync(SqliteTestFactory factory)
    {
        await using var db = factory.CreateDbContext();
        var task = new TaskItem
        {
            Name = "In-flight saves",
            Feature = new Feature { Name = "Feature", Project = new Project { Name = "Project" } },
            Status = WorkStatus.Todo,
            Priority = TaskPriority.Medium
        };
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
/// Test double: forwards every call to the real task service, but holds <c>UpdateAsync</c> until
/// the given task completes, so a test can act while a save is in flight.
/// </summary>
public class HeldUpdateTaskService : DispatchProxy
{
    private ITaskService inner = null!;
    private Task release = Task.CompletedTask;

    public static ITaskService Wrap(ITaskService inner, Task release)
    {
        var proxy = Create<ITaskService, HeldUpdateTaskService>();
        var self = (HeldUpdateTaskService)(object)proxy;
        self.inner = inner;
        self.release = release;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return targetMethod.Name == nameof(ITaskService.UpdateAsync)
            ? HeldAsync(targetMethod, args)
            : targetMethod.Invoke(inner, args);
    }

    private async Task<TaskItem> HeldAsync(MethodInfo method, object?[]? args)
    {
        await release;
        return await (Task<TaskItem>)method.Invoke(inner, args)!;
    }
}
