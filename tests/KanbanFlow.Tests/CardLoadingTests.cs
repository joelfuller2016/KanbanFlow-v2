using System.Reflection;
using KanbanFlow.Components.Pages;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests;

public sealed class CardLoadingTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task CardIndicator_WaitsForBothReadsUnlessClosed(bool delayComments, bool fail, bool close)
    {
        using var db = new SqliteTestFactory();
        await using var context = db.CreateDbContext();
        var card = new TaskItem
        {
            Name = "Loading",
            Feature = new Feature { Name = "Feature", Project = new Project { Name = "Project" } }
        };
        context.Tasks.Add(card);
        await context.SaveChangesAsync();

        var js = new LoadingRuntime();
        await using var page = new ProjectView();
        var view = typeof(ProjectView);
        view.GetProperty("JS", Private)!.SetValue(page, js);
        Task Rendered() => (Task)view.GetMethod("OnAfterRenderAsync", Private)!.Invoke(page, [false])!;
        await Rendered();
        view.GetMethod("BeginCardLoading", Private)!.Invoke(page, [card.Id]);
        var open = view.GetField("detailPanelOpen", Private)!;
        open.SetValue(page, true);

        var held = new HeldFactory();
        await using var panel = new TaskDetailPanel();
        var drawer = typeof(TaskDetailPanel);
        drawer.GetProperty("DbFactory", Private)!.SetValue(panel, delayComments ? held : db);
        drawer.GetProperty("FleetEvents", Private)!.SetValue(panel,
            new FleetCardEventStore(delayComments ? db : held, TimeProvider.System, new TaskService(db)));
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(panel.Task)] = card,
            [nameof(panel.IsOpen)] = true,
            [nameof(panel.OnInitialLoadCompleted)] =
                view.GetMethod("FinishCardLoadingAsync", Private)!.CreateDelegate<Func<Task>>(page)
        }).SetParameterProperties(panel);

        var load = (Task)drawer.GetMethod("OnParametersSetAsync", Private)!.Invoke(panel, null)!;
        await Rendered();
        Assert.False(load.IsCompleted);
        Assert.Equal(["card"], js.Signals);
        if (close)
        {
            open.SetValue(page, false);
            await Rendered();
            Assert.Equal(["card", null], js.Signals);
        }

        if (fail) held.Read.SetException(new InvalidOperationException("Read failed"));
        else held.Read.SetResult(db.CreateDbContext());
        await load;
        Assert.Equal(["card", null], js.Signals);
    }

    private sealed class HeldFactory : IDbContextFactory<AppDbContext>
    {
        public TaskCompletionSource<AppDbContext> Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AppDbContext CreateDbContext() => throw new NotSupportedException();
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Read.Task;
    }

    private sealed class LoadingRuntime : IJSRuntime
    {
        public List<string?> Signals { get; } = [];
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            InvokeAsync<T>(identifier, default, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args)
        {
            if (identifier == "KanbanFlow.loading") Signals.Add((string?)args![0]);
            return default;
        }
    }
}
