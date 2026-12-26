using System.Reflection;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetCardActivityPanelTests
{
    [Fact]
    public async Task ReopeningTheSectionReloadsActivityForTheSameCard()
    {
        using var db = new SqliteTestFactory();
        int taskId;
        using (var context = db.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            var task = new TaskItem { Name = "Reload activity", Feature = feature };
            context.Tasks.Add(task);
            context.SaveChanges();
            taskId = task.Id;
        }

        var assignments = new FleetAssignmentStore(db);
        var leases = new FleetLeaseStore(db, TimeProvider.System, assignments);
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-activity-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        try
        {
            var handoffs = new FleetHandoffStore(db, new TaskResourceService(db, new TaskAttachmentStorage(attachments)), new TaskService(db));
            var routing = new FleetRoutingService(db, assignments);
            var activity = new FleetCardActivityStore(db, leases, handoffs, routing);

            await using var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(activity)
                .BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var rendered = await renderer.Dispatcher.InvokeAsync(() =>
                renderer.RenderComponentAsync<FleetCardActivityPanel>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { [nameof(FleetCardActivityPanel.TaskId)] = taskId })));
            var panel = GetPanel(renderer, rendered);

            await InvokeAsync(renderer, panel, "ToggleAsync");
            var first = await HtmlAsync(renderer, rendered);
            Assert.Contains("No lane handoffs yet.", first);

            await handoffs.CreateAsync(taskId, new("pc:Birch", "claude-1", "Claude", "Posted after first open.", "Reload", null, null, null, "handoff"));

            await InvokeAsync(renderer, panel, "ToggleAsync");
            await InvokeAsync(renderer, panel, "ToggleAsync");
            var reopened = await HtmlAsync(renderer, rendered);
            Assert.Contains("Posted after first open.", reopened);
            Assert.Contains("data-testid=\"task-fleet-activity-refresh\"", reopened);

            await handoffs.CreateAsync(taskId, new("pc:Birch", "claude-1", "Claude", "Posted while the section stayed open.", "Refresh", null, null, null, "handoff"));
            await InvokeAsync(renderer, panel, "LoadAsync");
            var refreshed = await HtmlAsync(renderer, rendered);
            Assert.Contains("Posted while the section stayed open.", refreshed);
        }
        finally
        {
            try { Directory.Delete(attachments, true); } catch (IOException) { }
        }
    }

    private static FleetCardActivityPanel GetPanel(
        HtmlRenderer renderer, Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent rendered)
    {
        var inner = typeof(HtmlRenderer).GetField("_passiveHtmlRenderer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
        var componentId = (int)typeof(Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent)
            .GetField("_componentId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rendered)!;
        var getState = inner.GetType().GetMethod("GetComponentState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(int)]);
        var state = getState!.Invoke(inner, [componentId])!;
        return (FleetCardActivityPanel)state.GetType().GetProperty("Component")!.GetValue(state)!;
    }

    private static Task<string> HtmlAsync(HtmlRenderer renderer, Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent rendered) =>
        renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);

    private static Task InvokeAsync(HtmlRenderer renderer, FleetCardActivityPanel panel, string methodName) =>
        renderer.Dispatcher.InvokeAsync(async () =>
        {
            var method = typeof(FleetCardActivityPanel).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            await (Task)method.Invoke(panel, null)!;
            var render = typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic);
            render!.Invoke(panel, null);
        });
}
