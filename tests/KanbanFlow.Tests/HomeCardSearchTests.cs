using System.Net.Http.Json;
using KanbanFlow.Components.Pages;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests;

public sealed class HomeCardSearchTests
{
    [Fact]
    public async Task SearchEndpointLimitsTitleMatchesAndSupportsExactIds()
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Feature", Project = new Project { Name = "Board" } };
        db.Tasks.AddRange(Enumerable.Range(3617, 21).Select(id => new TaskItem
            { Id = id, Name = $"Entry {id}", Feature = feature, Status = WorkStatus.InProgress }));
        db.Tasks.Add(new TaskItem { Id = 3640, Name = "Réparer", Feature = feature });
        db.SaveChanges();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        builder.Services.AddScoped(_ => factory.CreateDbContext());
        builder.Services.AddScoped<ITaskService, TaskService>();
        await using var app = builder.Build();
        app.MapTaskEndpoints();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        async Task<int[]> Find(string term) =>
            (await client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/tasks/search?q=" + Uri.EscapeDataString(term)))!
                .Select(row => row.GetProperty("id").GetInt32()).ToArray();
        Assert.Equal(20, (await Find("entry")).Length);
        Assert.Equal(3640, Assert.Single(await Find("Réparer")));
        Assert.Equal(3640, Assert.Single(await Find("RÉPAR")));
        Assert.Empty(await Find("R.parer"));
        Assert.Equal(3617, Assert.Single(await Find("#3617")));
        Assert.Equal(3617, Assert.Single(await Find("3617")));
        Assert.Empty(await Find("Board"));
        Assert.Empty(await Find(" "));
    }

    [Theory]
    [InlineData("3617")]
    [InlineData("#3617")]
    [InlineData("fleet entry")]
    public async Task SearchOpensCardInItsProject(string query)
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Feature", Project = new Project { Name = "Board" } };
        db.Tasks.Add(new TaskItem { Id = 3617, Name = "Fix Fleet entry", Feature = feature, Status = WorkStatus.Review });
        db.SaveChanges();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory)
            .AddSingleton<ITaskService>(new TaskService(factory))
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .AddSingleton<NavigationManager>(new Navigation())
            .AddSingleton<IJSRuntime>(new StubJs())
            .AddSingleton<FleetAssignmentStore>()
            .BuildServiceProvider();
        await using var renderer = new HomeRenderer(services);
        await renderer.Search(query, $"/project/{feature.ProjectId}?task=3617");
    }

    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("http://localhost/", "http://localhost/");
    }

    private sealed class StubJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => default;
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => default;
    }

#pragma warning disable BL0006
    private sealed class HomeRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode)
            => componentActivator.CreateInstance(componentType);
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("Home render failed", exception);
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        public Task Search(string query, string url) => Dispatcher.InvokeAsync(async () =>
        {
            var id = AssignRootComponentId(InstantiateComponent(typeof(Home)));
            await RenderRootComponentAsync(id, ParameterView.Empty);
            RenderTreeFrame[] Frames()
            {
                var frames = GetCurrentRenderTreeFrames(id);
                return frames.Array.Take(frames.Count).ToArray();
            }
            var input = Frames().First(f => f.FrameType == RenderTreeFrameType.Attribute && f.AttributeName == "oninput");
            await DispatchEventAsync(input.AttributeEventHandlerId, null, new ChangeEventArgs { Value = query });
            var results = Frames();
            Assert.Contains(results, f => f.FrameType == RenderTreeFrameType.Attribute && f.AttributeName == "href" && Equals(f.AttributeValue, url));
            var text = string.Concat(results.Where(f => f.FrameType == RenderTreeFrameType.Text).Select(f => f.TextContent));
            foreach (var value in new[] { "3617", "Fix Fleet entry", "Board", "Review" }) Assert.Contains(value, text);
        });
    }
#pragma warning restore BL0006
}
