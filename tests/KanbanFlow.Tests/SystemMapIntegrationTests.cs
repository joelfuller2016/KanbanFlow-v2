using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class SystemMapIntegrationTests
{
    [Fact]
    public void SchemaPatcher_EnsureTaskSystemMapColumns_IsIdempotentAndAddsIndexOnLegacyDb()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE "Tasks" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_Tasks" PRIMARY KEY AUTOINCREMENT,
                    "FeatureId" INTEGER NOT NULL,
                    "Name" TEXT NOT NULL,
                    "Status" INTEGER NOT NULL,
                    "Priority" INTEGER NOT NULL,
                    "SortOrder" REAL NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL
                );
                """;
            setup.ExecuteNonQuery();
        }

        Assert.False(HasColumn(connection, "Tasks", "SystemMapViewSlug"));
        Assert.False(HasColumn(connection, "Tasks", "SystemMapNodeId"));

        SchemaPatcher.EnsureTaskSystemMapColumns(connection);
        SchemaPatcher.EnsureTaskSystemMapColumns(connection);

        Assert.True(HasColumn(connection, "Tasks", "SystemMapViewSlug"));
        Assert.True(HasColumn(connection, "Tasks", "SystemMapNodeId"));
        Assert.True(HasIndex(connection, "Tasks", "IX_Tasks_SystemMapNodeId"));
    }

    [Fact]
    public void SourceHelper_NormalizesIdentifiersAndBuildsOpenAndEmbedUris()
    {
        Assert.True(SystemMapSourceHelper.TryNormalizeMapIdentifier("  overview-v2 ", "SystemMapViewSlug", out var vSlug, out var err));
        Assert.Equal("overview-v2", vSlug);
        Assert.Null(err);

        Assert.True(SystemMapSourceHelper.TryNormalizeMapIdentifier("   ", "SystemMapNodeId", out var emptyId, out _));
        Assert.Null(emptyId);

        Assert.False(SystemMapSourceHelper.TryNormalizeMapIdentifier("bad node id", "SystemMapNodeId", out _, out var spaceErr));
        Assert.NotNull(spaceErr);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["KANBANFLOW_SYSTEM_MAP_STUDIO_URL"] = "http://127.0.0.1:5199",
                ["KANBANFLOW_SYSTEM_MAP_PUBLIC_URL"] = "https://systemmap.example.test"
            })
            .Build();

        Assert.Equal("http://127.0.0.1:5199", SystemMapSourceHelper.ResolveEffectiveStudioUrl(null, config));
        Assert.Equal("https://systemmap.example.test", SystemMapSourceHelper.ResolveBrowserStudioUrl(null, config));
        Assert.Equal("http://127.0.0.1:5131", SystemMapSourceHelper.ResolveBrowserStudioUrl("http://127.0.0.1:5131/", config));

        var openUri = SystemMapSourceHelper.BuildStudioOpenUri("http://127.0.0.1:5131/", "demo-sys", "overview", "api-svc");
        Assert.Equal("http://127.0.0.1:5131/#sys=demo-sys&view=overview&node=api-svc", openUri.ToString());

        var embedUri = SystemMapSourceHelper.BuildStudioEmbedUri(
            "http://127.0.0.1:5131",
            "demo-sys",
            "overview",
            "api-svc",
            kanbanProjectId: 7,
            kanbanOrigin: "http://127.0.0.1:5124");
        Assert.Equal(
            "http://127.0.0.1:5131/?embed=1&kfProject=7&kfOrigin=http%3A%2F%2F127.0.0.1%3A5124#sys=demo-sys&view=overview&node=api-svc",
            embedUri.ToString());
    }

    [Fact]
    public async Task TaskService_ValidatesPersistsAuditsAndClearsSystemMapLinks()
    {
        using var factory = new SqliteTestFactory();
        var featureId = SeedFeature(factory);
        var svc = new TaskService(factory);

        var created = await svc.CreateAsync(new TaskCreate(
            featureId,
            "Link on Create",
            SystemMapViewSlug: "overview",
            SystemMapNodeId: "api-gateway"), actor: "Joel Fuller");
        Assert.Equal("overview", created.SystemMapViewSlug);
        Assert.Equal("api-gateway", created.SystemMapNodeId);

        await Assert.ThrowsAsync<ValidationException>(() => svc.CreateAsync(new TaskCreate(
            featureId,
            "View Without Node",
            SystemMapViewSlug: "overview",
            SystemMapNodeId: null), actor: "Joel Fuller"));

        await Assert.ThrowsAsync<ValidationException>(() => svc.CreateAsync(new TaskCreate(
            featureId,
            "Invalid Node Chars",
            SystemMapNodeId: "bad/node?id"), actor: "Joel Fuller"));

        var tooLong = new string('a', SystemMapSourceHelper.MaxNodeIdentifierLength + 1);
        await Assert.ThrowsAsync<ValidationException>(() => svc.UpdateAsync(
            created.Id,
            new TaskUpdate(SystemMapNodeId: tooLong),
            actor: "Joel Fuller"));

        var updated = await svc.UpdateAsync(
            created.Id,
            new TaskUpdate(SystemMapViewSlug: "data-layer", SystemMapNodeId: "orders-db"),
            actor: "Joel Fuller");
        Assert.Equal("data-layer", updated.SystemMapViewSlug);
        Assert.Equal("orders-db", updated.SystemMapNodeId);

        await using (var db = factory.CreateDbContext())
        {
            var latestEvent = await db.ActivityEvents
                .Where(e => e.EntityType == "Task" && e.EntityId == created.Id && e.EventType == "TaskUpdated")
                .OrderByDescending(e => e.Id)
                .FirstAsync();
            Assert.Contains("orders-db", latestEvent.AfterJson ?? string.Empty);
        }

        var cleared = await svc.UpdateAsync(
            created.Id,
            new TaskUpdate(ClearSystemMapLink: true),
            actor: "Joel Fuller");
        Assert.Null(cleared.SystemMapViewSlug);
        Assert.Null(cleared.SystemMapNodeId);
    }

    [Fact]
    public async Task RestAndMcp_RoundTripSystemMapLinksAndQueryEndpoints()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId;
        int featureId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project
            {
                Name = "Studio Connected Project",
                SystemMapStudioUrl = "http://127.0.0.1:5131",
                SystemMapSlug = "demo-sys"
            };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;

            var feature = new Feature { ProjectId = projectId, Name = "Core Architecture" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            featureId = feature.Id;
        }

        await using var app = await StartMinimalApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // Create two tasks via REST: one linked to overview/api-svc, one unlinked
        using var createRes1 = await client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "Harden API Gateway",
            status = "InProgress",
            priority = "High",
            assignee = "Joel Fuller",
            systemMapViewSlug = "overview",
            systemMapNodeId = "api-svc"
        });
        createRes1.EnsureSuccessStatusCode();
        var t1 = await createRes1.Content.ReadFromJsonAsync<JsonElement>();
        var t1Id = t1.GetProperty("id").GetInt32();
        Assert.Equal("overview", t1.GetProperty("systemMapViewSlug").GetString());
        Assert.Equal("api-svc", t1.GetProperty("systemMapNodeId").GetString());

        using var createRes2 = await client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "Explicit Only Ticket",
            status = "Todo",
            priority = "Medium"
        });
        createRes2.EnsureSuccessStatusCode();
        var t2 = await createRes2.Content.ReadFromJsonAsync<JsonElement>();
        var t2Id = t2.GetProperty("id").GetInt32();

        // Check task, list, board, context projections include fields
        using var singleDoc = JsonDocument.Parse(await client.GetStringAsync($"/api/tasks/{t1Id}"));
        Assert.Equal("api-svc", singleDoc.RootElement.GetProperty("systemMapNodeId").GetString());

        using var listDoc = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{projectId}/tasks"));
        var listedT1 = listDoc.RootElement.EnumerateArray().First(x => x.GetProperty("id").GetInt32() == t1Id);
        Assert.Equal("overview", listedT1.GetProperty("systemMapViewSlug").GetString());

        using var boardDoc = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{projectId}/board"));
        Assert.True(boardDoc.RootElement.TryGetProperty("InProgress", out var inProgArray));
        Assert.Contains(inProgArray.EnumerateArray(), x => x.GetProperty("id").GetInt32() == t1Id && x.GetProperty("systemMapNodeId").GetString() == "api-svc");

        using var ctxDoc = JsonDocument.Parse(await client.GetStringAsync($"/api/tasks/{t1Id}/context"));
        Assert.Equal("api-svc", ctxDoc.RootElement.GetProperty("task").GetProperty("systemMapNodeId").GetString());

        // Query /system-map/tickets by nodeId + explicit taskIds
        using var ticketsDoc = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{projectId}/system-map/tickets?view=overview&nodeId=api-svc&taskIds={t2Id}"));
        Assert.Equal(2, ticketsDoc.RootElement.GetProperty("count").GetInt32());
        var returnedTickets = ticketsDoc.RootElement.GetProperty("tickets").EnumerateArray().ToList();
        Assert.Contains(returnedTickets, t => t.GetProperty("id").GetInt32() == t1Id && t.GetProperty("url").GetString() == $"/project/{projectId}?task={t1Id}");
        Assert.Contains(returnedTickets, t => t.GetProperty("id").GetInt32() == t2Id);

        // Invalid taskIds returns 400; missing project returns 404
        using var badIdsRes = await client.GetAsync($"/api/projects/{projectId}/system-map/tickets?taskIds=abc");
        Assert.Equal(HttpStatusCode.BadRequest, badIdsRes.StatusCode);

        using var missingProjRes = await client.GetAsync("/api/projects/999999/system-map/tickets");
        Assert.Equal(HttpStatusCode.NotFound, missingProjRes.StatusCode);

        // Query /system-map/summary
        using var summaryDoc = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{projectId}/system-map/summary"));
        Assert.Equal(1, summaryDoc.RootElement.GetProperty("totalLinkedTasks").GetInt32());
        var firstNode = summaryDoc.RootElement.GetProperty("nodes").EnumerateArray().Single();
        Assert.Equal("overview", firstNode.GetProperty("viewSlug").GetString());
        Assert.Equal("api-svc", firstNode.GetProperty("nodeId").GetString());
        Assert.Equal(1, firstNode.GetProperty("inProgressCount").GetInt32());
        Assert.Single(firstNode.GetProperty("sampleTickets").EnumerateArray());

        // PUT clear link via REST
        using var clearRes = await client.PutAsJsonAsync($"/api/tasks/{t1Id}", new { name = "Harden API Gateway", clearSystemMapLink = true });
        clearRes.EnsureSuccessStatusCode();
        var clearedJson = await clearRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, clearedJson.GetProperty("systemMapNodeId").ValueKind);

        // Native MCP round-trip
        var mcpSvc = new TaskService(factory);
        var mcpCreated = await KanbanMcpTools.CreateTask(
            mcpSvc,
            featureId,
            "MCP Linked Task",
            systemMapViewSlug: "overview",
            systemMapNodeId: "orders-db",
            actor: "Joel Fuller");
        Assert.Equal("overview", mcpCreated.SystemMapViewSlug);
        Assert.Equal("orders-db", mcpCreated.SystemMapNodeId);

        var mcpDetail = await KanbanMcpTools.GetTask(factory, mcpCreated.Id);
        Assert.Equal("orders-db", mcpDetail.SystemMapNodeId);

        var mcpCleared = await KanbanMcpTools.UpdateTask(
            mcpSvc,
            mcpCreated.Id,
            new TaskUpdate(ClearSystemMapLink: true),
            actor: "Joel Fuller");
        Assert.Null(mcpCleared.SystemMapNodeId);
    }

    [Fact]
    public async Task SystemMapLoader_LoadNodeCatalogAsync_ParsesAnyBundleViewsAndNodes()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var stubApp = builder.Build();
        stubApp.MapGet("/api/systems/{slug}/bundle", (string slug) => new
        {
            slug,
            title = "Generic Studio Workspace",
            defaultViewSlug = "overview",
            viewOrder = new[]
            {
                new
                {
                    id = "overview",
                    title = "Overview Graph",
                    tabLabel = "Overview",
                    nodes = new[]
                    {
                        new { id = "web-app", zone = "edge", title = "Public Web", sub = "Next.js", type = "Frontend", status = "Live" },
                        new { id = "worker", zone = "jobs", title = "Background Worker", sub = "Hangfire", type = "Service", status = "Planned" }
                    }
                }
            }
        });
        await stubApp.StartAsync();

        var studioUrl = stubApp.Urls.Single();
        var loader = new SystemMapLoader(httpClientFactory: new StubHttpClientFactory());
        var project = new Project
        {
            Id = 42,
            Name = "Any Project",
            SystemMapStudioUrl = studioUrl,
            SystemMapSlug = "generic-sys"
        };

        var catalog = await loader.LoadNodeCatalogAsync(project);
        Assert.True(catalog.Success);
        Assert.Equal("Generic Studio Workspace", catalog.SystemTitle);
        Assert.Equal("overview", catalog.DefaultViewSlug);
        Assert.Equal(2, catalog.Nodes.Count);
        Assert.Equal("web-app", catalog.Nodes[0].NodeId);
        Assert.Equal("Overview", catalog.Nodes[0].ViewTitle);
    }

    private static int SeedFeature(SqliteTestFactory factory)
    {
        using var db = factory.CreateDbContext();
        var p = new Project { Name = "System Map Test Project" };
        db.Projects.Add(p);
        db.SaveChanges();
        var f = new Feature { ProjectId = p.Id, Name = "System Map Test Feature" };
        db.Features.Add(f);
        db.SaveChanges();
        return f.Id;
    }

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool HasIndex(SqliteConnection connection, string table, string indexName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA index_list(\"{table}\");";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), indexName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static async Task<WebApplication> StartMinimalApiAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddScoped(_ => factory.CreateDbContext());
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

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
