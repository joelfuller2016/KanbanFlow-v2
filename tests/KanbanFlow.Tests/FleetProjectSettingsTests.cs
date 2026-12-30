using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetProjectSettingsTests
{
    private const int ProjectId = 10;

    [Fact]
    public async Task EndpointSavesEverySettingAndAuditsTheChange()
    {
        using var factory = new SqliteFileTestFactory();
        await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var saved = await client.PutAsJsonAsync(SettingsUrl, new
        {
            repositoryName = "owner/new-repo", defaultBranch = "release/1.x", queueOnly = false, maxInReview = 3, actor = "Joel"
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{ProjectId}/fleet-queue");
        Assert.Equal("owner/new-repo", view.GetProperty("defaultRepository").GetString());
        Assert.Equal("release/1.x", view.GetProperty("defaultBranch").GetString());
        Assert.False(view.GetProperty("queueOnly").GetBoolean());
        Assert.Equal(3, view.GetProperty("maxInReview").GetInt32());

        await using var db = factory.CreateDbContext();
        var audit = Assert.Single(await db.ActivityEvents.AsNoTracking()
            .Where(e => e.ProjectId == ProjectId && e.EntityType == nameof(Project) && e.Actor == "Joel").ToListAsync());
        Assert.Contains("owner/old-repo", audit.BeforeJson);
        Assert.Contains("owner/new-repo", audit.AfterJson);
    }

    [Theory]
    [InlineData("{\"maxInReview\":0}", "maxInReview")]
    [InlineData("{\"maxInReview\":-1}", "maxInReview")]
    [InlineData("{\"repositoryName\":\"no-owner\"}", "repository")]
    [InlineData("{\"repositoryName\":\"https://github.com/owner/name\"}", "repository")]
    [InlineData("{\"repositoryName\":\"owner/name;rm\"}", "repository")]
    [InlineData("{\"repositoryName\":\"owner/..\"}", "repository")]
    [InlineData("{\"defaultBranch\":\"has space\"}", "defaultBranch")]
    [InlineData("{\"defaultBranch\":\"--upload-pack=x\"}", "defaultBranch")]
    [InlineData("{\"defaultBranch\":\"a..b\"}", "defaultBranch")]
    [InlineData("{\"defaultBranch\":\"feature/\"}", "defaultBranch")]
    [InlineData("{\"defaultBranch\":\"main.lock\"}", "defaultBranch")]
    [InlineData("{\"repositoryName\":\"owner/valid\",\"defaultBranch\":\"main\",\"maxInReview\":0}", "maxInReview")]
    public async Task EndpointRejectsInvalidValuesAndSavesNothing(string body, string field)
    {
        using var factory = new SqliteFileTestFactory();
        await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PutAsync(SettingsUrl, content);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(field, error.GetProperty("message").GetString());
        await AssertUnchangedAsync(factory);
    }

    [Fact]
    public async Task DialogShowsCurrentSettingsAndSavesEdits()
    {
        using var factory = new SqliteFileTestFactory();
        await SeedAsync(factory);
        await using var dialog = await DialogHost.OpenAsync(factory);

        var html = await dialog.HtmlAsync();
        Assert.Contains("value=\"owner/old-repo\"", html);
        Assert.Contains("value=\"main\"", html);
        Assert.Contains("value=\"20\"", html);
        Assert.Contains("for=\"fleet-settings-repository\"", html);

        dialog.Set("repository", " owner/new-repo ");
        dialog.Set("branch", "develop");
        dialog.Set("reviewCap", "5");
        dialog.Set("queueOnly", false);
        await dialog.SaveAsync();

        Assert.Equal(1, dialog.SavedCount);
        await using var db = factory.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == ProjectId);
        Assert.Equal("owner/new-repo", project.RepositoryName);
        Assert.Equal("develop", project.FleetDefaultBranch);
        Assert.Equal(5, project.FleetMaxInReview);
        Assert.False(project.FleetQueueOnly);
    }

    [Theory]
    [InlineData("reviewCap", "0", "whole number of 1 or more")]
    [InlineData("reviewCap", "lots", "whole number of 1 or more")]
    [InlineData("reviewCap", "", "whole number of 1 or more")]
    [InlineData("repository", "not-a-repo", "owner/name")]
    [InlineData("branch", "bad branch", "not a valid git branch name")]
    public async Task DialogShowsAnErrorAndSavesNothingForInvalidValues(string field, string value, string message)
    {
        using var factory = new SqliteFileTestFactory();
        await SeedAsync(factory);
        await using var dialog = await DialogHost.OpenAsync(factory);

        dialog.Set(field, value);
        await dialog.SaveAsync();

        var html = await dialog.HtmlAsync();
        Assert.Contains("role=\"alert\"", html);
        Assert.Contains(message, html);
        Assert.Equal(0, dialog.SavedCount);
        await AssertUnchangedAsync(factory);
    }

    [Fact]
    public async Task DialogDoesNotPinARepositoryTheOwnerDidNotEdit()
    {
        using var factory = new SqliteFileTestFactory();
        await SeedAsync(factory, repositoryName: null, repositoryUrl: "https://github.com/owner/linked");
        await using var dialog = await DialogHost.OpenAsync(factory);
        Assert.Contains("value=\"owner/linked\"", await dialog.HtmlAsync());

        dialog.Set("reviewCap", "7");
        await dialog.SaveAsync();

        await using var db = factory.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == ProjectId);
        Assert.Equal(7, project.FleetMaxInReview);
        Assert.Null(project.RepositoryName);
    }

    private static string SettingsUrl => $"/api/projects/{ProjectId}/fleet-queue/settings";

    private static async Task AssertUnchangedAsync(SqliteFileTestFactory factory)
    {
        await using var db = factory.CreateDbContext();
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == ProjectId);
        Assert.Equal("owner/old-repo", project.RepositoryName);
        Assert.Equal("main", project.FleetDefaultBranch);
        Assert.Equal(20, project.FleetMaxInReview);
        Assert.True(project.FleetQueueOnly);
    }

    private static async Task SeedAsync(
        SqliteFileTestFactory factory, string? repositoryName = "owner/old-repo", string? repositoryUrl = null)
    {
        await using var db = factory.CreateDbContext();
        FleetWorkQueueSchema.EnsureSchema(db);
        FleetHandoffPipelineSchema.EnsureSchema(db);
        db.Projects.Add(new Project
        {
            Id = ProjectId, Name = "Settings", RepositoryName = repositoryName, RepositoryUrl = repositoryUrl,
            FleetDefaultBranch = "main"
        });
        await db.SaveChangesAsync();
    }

    private static void AddQueue(IServiceCollection services, SqliteFileTestFactory factory) => services
        .AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString))
        .AddSingleton(TimeProvider.System)
        .AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false })
        .AddSingleton<FleetHeartbeatStore>()
        .AddScoped<FleetAssignmentStore>()
        .AddScoped<FleetWorkQueueStore>();

    private static async Task<WebApplication> StartAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        AddQueue(builder.Services, factory);
        var app = builder.Build();
        app.MapFleetQueueEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class DialogHost : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly HtmlRenderer renderer;
        private HtmlRootComponent root;
        private FleetProjectSettingsDialog dialog = default!;

        private DialogHost(ServiceProvider services)
        {
            this.services = services;
            renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public int SavedCount { get; private set; }

        public static async Task<DialogHost> OpenAsync(SqliteFileTestFactory factory)
        {
            var collection = new ServiceCollection().AddLogging();
            AddQueue(collection, factory);
            var host = new DialogHost(collection.BuildServiceProvider());
            host.root = await host.renderer.Dispatcher.InvokeAsync(() =>
                host.renderer.RenderComponentAsync<FleetProjectSettingsDialog>(ParameterView.FromDictionary(
                    new Dictionary<string, object?>
                    {
                        [nameof(FleetProjectSettingsDialog.ProjectId)] = ProjectId,
                        [nameof(FleetProjectSettingsDialog.OnSaved)] =
                            EventCallback.Factory.Create(host, () => { host.SavedCount++; })
                    })));
            host.dialog = host.FindDialog();
            return host;
        }

        public void Set(string field, object value) => typeof(FleetProjectSettingsDialog)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, value);

        public Task SaveAsync() => renderer.Dispatcher.InvokeAsync(async () =>
        {
            await (Task)typeof(FleetProjectSettingsDialog)
                .GetMethod("SaveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null)!;
            typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dialog, null);
        });

        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        private FleetProjectSettingsDialog FindDialog()
        {
            var inner = typeof(HtmlRenderer).GetField("_passiveHtmlRenderer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(renderer)!;
            var id = (int)typeof(HtmlRootComponent)
                .GetField("_componentId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(root)!;
            var state = inner.GetType().GetMethod("GetComponentState",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(int)])!.Invoke(inner, [id])!;
            return (FleetProjectSettingsDialog)state.GetType().GetProperty("Component")!.GetValue(state)!;
        }

        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
