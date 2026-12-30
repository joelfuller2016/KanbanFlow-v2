using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetCardSummaryHeaderTests
{
    [Fact]
    public async Task CardWithNoMilestonesShowsTheEmptySummaryHeader()
    {
        using var factory = new SqliteFileTestFactory();
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Id = 10, Name = "BrewTopia" };
            var feature = new Feature { Id = 1, ProjectId = 10, Name = "Ops" };
            var task = new TaskItem { Name = "No bot updates", Feature = feature, Status = WorkStatus.Todo };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ITaskService>(_ => new TaskService(factory))
            .AddSingleton<FleetCardEventStore>()
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var rendered = await renderer.Dispatcher.InvokeAsync(() =>
            renderer.RenderComponentAsync<FleetCardSummaryHeader>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(FleetCardSummaryHeader.TaskId)] = taskId })));
        var html = await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
        Assert.Contains("data-testid=\"fleet-card-summary\"", html);
        Assert.Contains("No bot updates yet · 0 of 0 done", html);
    }
}
