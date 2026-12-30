using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetQueuePanelTests
{
    [Fact]
    public async Task QueueEntriesShowTheCardNumberLinkedToTheCard()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            FleetWorkQueueSchema.EnsureSchema(db);
            db.Add(new Project { Id = 10, Name = "BrewTopia", ReadinessPolicy = ReadinessPolicy.Off });
            db.Add(new Feature { Id = 1, ProjectId = 10, Name = "Ops" });
            db.Tasks.Add(new TaskItem { Id = 3617, Name = "Queue card", Status = WorkStatus.Todo, FeatureId = 1 });
            db.FleetWorkQueueItems.Add(new FleetWorkQueueItem
            {
                ProjectId = 10, TaskId = 3617, Position = 1, QueuedBy = "owner",
                Status = FleetWorkQueueStatuses.Queued, Stage = FleetWorkQueueStages.Build, Role = FleetWorkQueueRoles.Dev
            });
            await db.SaveChangesAsync();
        }

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString))
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new FleetWorkerOptions())
            .AddSingleton<FleetHeartbeatStore>()
            .AddScoped<FleetAssignmentStore>()
            .AddScoped<FleetLeaseStore>()
            .AddScoped<ITaskService, TaskService>()
            .AddSingleton(new TaskAttachmentStorage(Path.Combine(Path.GetTempPath(), $"kf-queue-panel-{Guid.NewGuid():N}")))
            .AddScoped<ITaskResourceService, TaskResourceService>()
            .AddScoped<FleetHandoffStore>()
            .AddScoped<FleetCardEventStore>()
            .AddScoped<FleetWorkQueueStore>()
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var rendered = await renderer.Dispatcher.InvokeAsync(() =>
            renderer.RenderComponentAsync<FleetQueuePanel>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(FleetQueuePanel.ProjectId)] = 10 })));
        var html = await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
        Assert.Contains(">#1<", html);
        Assert.Contains("data-testid=\"fleet-queue-card-3617\"", html);
        Assert.Contains("#3617", html);
        Assert.Contains("/project/10?view=fleet&amp;task=3617", html);
    }
}
