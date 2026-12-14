using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class ProjectRepositoryMetadataTests
{
    [Fact]
    public void TryNormalizeName_And_Url_ValidateConstraintsCleanly()
    {
        Assert.True(ProjectRepositoryHelper.TryNormalizeName("  owner/repo  ", out var name, out var nameErr));
        Assert.Equal("owner/repo", name);
        Assert.Null(nameErr);

        Assert.True(ProjectRepositoryHelper.TryNormalizeName("   ", out var clearedName, out _));
        Assert.Null(clearedName);

        Assert.False(ProjectRepositoryHelper.TryNormalizeName(new string('a', 201), out _, out _));
        Assert.False(ProjectRepositoryHelper.TryNormalizeName("bad\nname", out _, out _));

        Assert.True(ProjectRepositoryHelper.TryNormalizeUrl("  https://github.com/owner/repo  ", out var httpsUrl, out var urlErr));
        Assert.Equal("https://github.com/owner/repo", httpsUrl);
        Assert.Null(urlErr);

        Assert.True(ProjectRepositoryHelper.TryNormalizeUrl("http://localhost:8080/repo", out var httpUrl, out _));
        Assert.Equal("http://localhost:8080/repo", httpUrl);

        Assert.True(ProjectRepositoryHelper.TryNormalizeUrl(" ", out var emptyUrl, out _));
        Assert.Null(emptyUrl);

        Assert.False(ProjectRepositoryHelper.TryNormalizeUrl("javascript:alert(1)", out _, out _));
        Assert.False(ProjectRepositoryHelper.TryNormalizeUrl("file:///C:/repos/demo", out _, out _));
        Assert.False(ProjectRepositoryHelper.TryNormalizeUrl("not-a-url", out _, out _));
        Assert.False(ProjectRepositoryHelper.TryNormalizeUrl("https://example.com/" + new string('x', 2050), out _, out _));
        Assert.False(ProjectRepositoryHelper.TryNormalizeUrl("https://example.com/\npath", out _, out _));
    }

    [Fact]
    public void ResolveDisplay_PrefersExplicit_DerivesFromUrl_AndFallsBackToSyncConfig()
    {
        var explicitDisplay = ProjectRepositoryHelper.ResolveDisplay(
            "owner/custom",
            "https://github.com/owner/repo",
            ProjectSyncProvider.GitHub,
            "ignored",
            "ignored-repo");
        Assert.NotNull(explicitDisplay);
        Assert.Equal("owner/custom", explicitDisplay.Name);
        Assert.Equal("https://github.com/owner/repo", explicitDisplay.Url);
        Assert.False(explicitDisplay.IsDerivedFromSync);

        var urlOnly = ProjectRepositoryHelper.ResolveDisplay(null, "https://github.com/octocat/Hello-World.git");
        Assert.NotNull(urlOnly);
        Assert.Equal("octocat/Hello-World", urlOnly.Name);
        Assert.Equal("https://github.com/octocat/Hello-World.git", urlOnly.Url);
        Assert.False(urlOnly.IsDerivedFromSync);

        var githubSync = ProjectRepositoryHelper.ResolveDisplay(
            null,
            null,
            ProjectSyncProvider.GitHub,
            "octo-org",
            "kanban-app");
        Assert.NotNull(githubSync);
        Assert.Equal("octo-org/kanban-app", githubSync.Name);
        Assert.Equal("https://github.com/octo-org/kanban-app", githubSync.Url);
        Assert.True(githubSync.IsDerivedFromSync);

        var adoSync = ProjectRepositoryHelper.ResolveDisplay(
            null,
            null,
            ProjectSyncProvider.AzureDevOps,
            "https://dev.azure.com/example-org",
            "web rewrite");
        Assert.NotNull(adoSync);
        Assert.Equal("web rewrite", adoSync.Name);
        Assert.Equal("https://dev.azure.com/example-org/web%20rewrite", adoSync.Url);
        Assert.True(adoSync.IsDerivedFromSync);

        Assert.Null(ProjectRepositoryHelper.ResolveDisplay(null, null));
    }

    [Fact]
    public void SchemaPatcher_EnsureProjectSyncColumns_AddsRepositoryColumnsIdempotently()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE Projects (
                    Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    Description TEXT NULL,
                    Goals TEXT NULL,
                    Readme TEXT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                INSERT INTO Projects (Name, CreatedAt, UpdatedAt)
                VALUES ('Legacy Board', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                """;
            cmd.ExecuteNonQuery();
        }

        SchemaPatcher.EnsureProjectSyncColumns(connection);
        SchemaPatcher.EnsureProjectSyncColumns(connection);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info('Projects')";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        Assert.Contains("RepositoryName", columns);
        Assert.Contains("RepositoryUrl", columns);
    }

    [Fact]
    public async Task ProjectRestAndMcp_RoundTripAndPartiallyUpdateRepositoryMetadata()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartMinimalApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // Reject invalid URL on POST
        using (var badPost = await client.PostAsJsonAsync("/api/projects", new
        {
            name = "Invalid Repo Project",
            repositoryUrl = "javascript:alert(1)"
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badPost.StatusCode);
        }

        // Create project with valid RepositoryName + RepositoryUrl
        int projectId;
        using (var postResp = await client.PostAsJsonAsync("/api/projects", new
        {
            name = "Repo Demo",
            repositoryName = "  owner/demo-repo  ",
            repositoryUrl = "  https://github.com/owner/demo-repo  "
        }))
        {
            Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
            var created = await postResp.Content.ReadFromJsonAsync<JsonElement>();
            projectId = created.GetProperty("id").GetInt32();
            Assert.Equal("owner/demo-repo", created.GetProperty("repositoryName").GetString());
            Assert.Equal("https://github.com/owner/demo-repo", created.GetProperty("repositoryUrl").GetString());
        }

        // Verify GET /api/projects, GET /api/projects/{id}, and GET /api/projects/{id}/context
        using (var listResp = await client.GetAsync("/api/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            var listJson = await listResp.Content.ReadFromJsonAsync<JsonElement>();
            var entry = listJson.EnumerateArray().Single(p => p.GetProperty("id").GetInt32() == projectId);
            Assert.Equal("owner/demo-repo", entry.GetProperty("repositoryName").GetString());
            Assert.Equal("https://github.com/owner/demo-repo", entry.GetProperty("repositoryUrl").GetString());
        }

        using (var getResp = await client.GetAsync($"/api/projects/{projectId}"))
        {
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            var projJson = await getResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("owner/demo-repo", projJson.GetProperty("repositoryName").GetString());
            Assert.Equal("https://github.com/owner/demo-repo", projJson.GetProperty("repositoryUrl").GetString());
        }

        using (var ctxResp = await client.GetAsync($"/api/projects/{projectId}/context"))
        {
            Assert.Equal(HttpStatusCode.OK, ctxResp.StatusCode);
            var ctxJson = await ctxResp.Content.ReadFromJsonAsync<JsonElement>();
            var projObj = ctxJson.GetProperty("project");
            Assert.Equal("owner/demo-repo", projObj.GetProperty("repositoryName").GetString());
            Assert.Equal("https://github.com/owner/demo-repo", projObj.GetProperty("repositoryUrl").GetString());
        }

        // Verify MCP tools return the stored metadata
        var mcpList = await KanbanMcpTools.ListProjects(factory);
        var mcpSummary = Assert.Single(mcpList, p => p.Id == projectId);
        Assert.Equal("owner/demo-repo", mcpSummary.RepositoryName);
        Assert.Equal("https://github.com/owner/demo-repo", mcpSummary.RepositoryUrl);

        var mcpCtx = await KanbanMcpTools.GetProjectContext(factory, projectId);
        Assert.Equal("owner/demo-repo", mcpCtx.RepositoryName);
        Assert.Equal("https://github.com/owner/demo-repo", mcpCtx.RepositoryUrl);

        // Partial PUT omitting repository fields preserves them
        using (var renameResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            name = "Repo Demo Renamed"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, renameResp.StatusCode);
            var renamed = await renameResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("owner/demo-repo", renamed.GetProperty("repositoryName").GetString());
            Assert.Equal("https://github.com/owner/demo-repo", renamed.GetProperty("repositoryUrl").GetString());
        }

        // Reject invalid URL on PUT
        using (var badPut = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            name = "Repo Demo Renamed",
            repositoryUrl = "ftp://example.com/repo"
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badPut.StatusCode);
        }

        // Whitespace clears repository fields back to null
        using (var clearResp = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            name = "Repo Demo Renamed",
            repositoryName = "   ",
            repositoryUrl = ""
        }))
        {
            Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
            var cleared = await clearResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, cleared.GetProperty("repositoryName").ValueKind);
            Assert.Equal(JsonValueKind.Null, cleared.GetProperty("repositoryUrl").ValueKind);
        }
    }

    private static async Task<WebApplication> StartMinimalApiAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<ITaskDependencyService, TaskDependencyService>();
        builder.Services.AddScoped<IIdeaService, IdeaService>();
        builder.Services.AddScoped<IMemoryService, MemoryService>();
        builder.Services.AddScoped<IExternalWorkItemService, ExternalWorkItemService>();
        builder.Services.AddSingleton<IMemorySearch>(_ => throw new NotSupportedException());

        var app = builder.Build();
        app.MapApiEndpoints();
        await app.StartAsync();
        return app;
    }
}
