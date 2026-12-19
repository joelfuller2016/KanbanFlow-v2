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
using Microsoft.AspNetCore.Components;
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
        Assert.Equal("http://127.0.0.1:5131/#/demo-sys/overview?node=api-svc", openUri.ToString());

        var embedUri = SystemMapSourceHelper.BuildStudioEmbedUri(
            "http://127.0.0.1:5131",
            "demo-sys",
            "overview",
            "api-svc",
            kanbanProjectId: 7,
            kanbanOrigin: "http://127.0.0.1:5124");
        Assert.Equal(
            "http://127.0.0.1:5131/?embed=1&kfProject=7&kfOrigin=http%3A%2F%2F127.0.0.1%3A5124#/demo-sys/overview?node=api-svc",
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

        // View-agnostic task (NodeId without ViewSlug) appears when querying a view's tickets list
        using var createRes3 = await client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "View Agnostic Node Link",
            status = "Todo",
            priority = "Low",
            systemMapNodeId = "shared-node"
        });
        createRes3.EnsureSuccessStatusCode();
        var t3Id = (await createRes3.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        using var viewTicketsDoc = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{projectId}/system-map/tickets?view=overview"));
        var viewTicketIds = viewTicketsDoc.RootElement.GetProperty("tickets").EnumerateArray().Select(x => x.GetProperty("id").GetInt32()).ToList();
        Assert.Contains(t1Id, viewTicketIds);
        Assert.Contains(t3Id, viewTicketIds);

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

    [Fact]
    public async Task ExportPipeline_SupportsGenericStudioDiagrams_WithoutEnvsqlOrDbMigration()
    {
        using var factory = new SqliteTestFactory();
        int projectId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project
            {
                Name = "KanbanFlow Architecture Preview",
                RepositoryName = "joelfuller2016/KanbanFlow-v2",
                RepositoryUrl = "https://github.com/joelfuller2016/KanbanFlow-v2",
                SystemMapSlug = "kanbanflow-v2"
            };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;

            var feature = new Feature { ProjectId = projectId, Name = "Architecture" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();

            db.Tasks.Add(new TaskItem
            {
                FeatureId = feature.Id,
                Name = "Verify generic diagram export",
                Status = WorkStatus.Review,
                Priority = TaskPriority.High,
                SystemMapViewSlug = "network-topology",
                SystemMapNodeId = "blazor-server-ui",
                SortOrder = 100
            });
            await db.SaveChangesAsync();
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var stubApp = builder.Build();
        stubApp.MapGet("/api/systems/{slug}/bundle", (string slug) => new
        {
            slug,
            title = "KanbanFlow-v2 Platform Architecture & Network",
            defaultViewSlug = "network-topology",
            nodeW = 244,
            nodeH = 66,
            viewOrder = new object[]
            {
                new
                {
                    id = "network-topology",
                    title = "Network & Runtime Topology",
                    tabLabel = "Network Topology",
                    viewKind = "graph",
                    hintText = "Inspect runtime surfaces and local daemons.",
                    worldW = 900,
                    worldH = 400,
                    zones = new[] { new { id = "app", x = 10, y = 10, w = 320, h = 180, accent = "#10b981", title = "App Surfaces", sub = "Blazor & API" } },
                    nodes = new[] { new { id = "blazor-server-ui", zone = "app", x = 24, y = 50, title = "Blazor Server UI", sub = "SignalR", type = "Frontend", status = "Live", summary = "Interactive Blazor UI." } },
                    edges = Array.Empty<object>()
                },
                new
                {
                    id = "entity-model",
                    title = "SQLite & EF Core 10 Entity Model",
                    tabLabel = "Entity Model",
                    viewKind = "graph",
                    hintText = "Inspect SQLite tables and FKs.",
                    worldW = 900,
                    worldH = 400,
                    zones = new[] { new { id = "db", x = 10, y = 10, w = 320, h = 180, accent = "#a855f7", title = "Core Tables", sub = "SQLite" } },
                    nodes = new[] { new { id = "tbl-tasks", zone = "db", x = 24, y = 50, title = "Tasks (TaskItem)", sub = "SQLite table", type = "Table", status = "Live", summary = "Primary work items." } },
                    edges = Array.Empty<object>()
                },
                new
                {
                    id = "service-directory",
                    title = "Host & Endpoint Service Directory",
                    tabLabel = "Service Directory",
                    viewKind = "directory",
                    hintText = "Directory view",
                    worldW = 900,
                    worldH = 400,
                    zones = Array.Empty<object>(),
                    nodes = Array.Empty<object>(),
                    edges = Array.Empty<object>()
                }
            }
        });
        await stubApp.StartAsync();

        var studioUrl = stubApp.Urls.Single();
        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.FindAsync(projectId);
            project!.SystemMapStudioUrl = studioUrl;
            await db.SaveChangesAsync();
        }

        var loader = new SystemMapLoader(httpClientFactory: new StubHttpClientFactory());
        var (_, availability) = await loader.LoadResolvedAsync(new SystemMapSourceConfig(projectId, studioUrl, "kanbanflow-v2", null, null));
        Assert.True(availability.Available);
        Assert.Null(availability.DiagnosticError);
        Assert.Equal("network-topology", availability.MainDiagramViewKey);
        Assert.Equal("Network & Runtime Topology", availability.MainDiagramTitle);
        Assert.Equal("entity-model", availability.SecondaryDiagramViewKey);
        Assert.Equal("SQLite & EF Core 10 Entity Model", availability.SecondaryDiagramTitle);

        var exportService = new ProjectPlanExportService(
            factory,
            loader,
            new ProjectPlanReportBuilder(new MarkdownRenderer()),
            new NoopPdfRenderer());

        var caps = await exportService.GetCapabilitiesAsync(projectId);
        Assert.NotNull(caps);
        Assert.True(caps!.HasSystemMap);
        Assert.Null(caps.SystemMapError);
        Assert.Equal(1, caps.MainDiagramNodes);
        Assert.Equal(1, caps.DbMigrationNodes);
        Assert.Equal("Network & Runtime Topology", caps.MainDiagramTitle);
        Assert.Equal("SQLite & EF Core 10 Entity Model", caps.SecondaryDiagramTitle);

        var exportResult = await exportService.ExportAsync(
            projectId,
            new ProjectPlanExportOptions
            {
                DetailLevel = "executive",
                IncludeSystemMapping = true,
                IncludeMainDiagram = true,
                IncludeDbMigrationDiagram = true,
                IncludeDiagramLegends = true
            },
            generatePdf: false);

        Assert.NotNull(exportResult);
        Assert.Contains("Network &amp; Runtime Topology", exportResult!.HtmlContent, StringComparison.Ordinal);
        Assert.Contains("SQLite &amp; EF Core 10 Entity Model", exportResult.HtmlContent, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"report-diagram-network-topology\"", exportResult.HtmlContent, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"report-diagram-entity-model\"", exportResult.HtmlContent, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"legend-network-topology-1\"", exportResult.HtmlContent, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"legend-entity-model-1\"", exportResult.HtmlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("service-directory", exportResult.HtmlContent, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderView_UsesPopulatedOrderedView_WhenDictionaryEntryIsEmptyMetadata()
    {
        var data = SystemMapLoader.ParseContent("""
            {
              "viewOrder": [{
                "id": "envsql", "title": "Architecture", "worldW": 800, "worldH": 400,
                "zones": [{ "id": "z1", "title": "Core", "sub": "", "x": 10, "y": 10, "w": 300, "h": 150, "accent": "#2563eb" }],
                "nodes": [{ "id": "api-node", "zone": "z1", "x": 20, "y": 40, "title": "Orders API", "sub": "Core", "type": "Service", "status": "Live" }],
                "edges": []
              }],
              "views": { "envsql": { "id": "envsql", "title": "Architecture", "nodes": [] } }
            }
            """);

        var selection = SystemMapLoader.ResolveExportViews(data);
        Assert.Equal("envsql", selection.MainViewKey);
        Assert.Equal(1, selection.MainNodeCount);

        var diagram = SystemMapSvgRenderer.RenderView(data, "envsql", "Main Diagram", "Architecture");
        Assert.NotNull(diagram);
        Assert.Equal(selection.MainNodeCount, diagram.NodeCount);
        var entry = Assert.Single(Assert.Single(diagram.LegendZones).Entries);
        Assert.Equal("Orders API", entry.Title);
    }

    [Fact]
    public void ParseContent_HydratesExecutiveLabels_OnViewsThatExistOnlyInViewOrder()
    {
        var data = SystemMapLoader.ParseContent("""
            {
              "viewOrder": [{
                "id": "overview", "title": "Overview", "worldW": 800, "worldH": 400,
                "zones": [{ "id": "z1", "title": "Core tier", "sub": "", "x": 10, "y": 10, "w": 300, "h": 150, "accent": "#2563eb",
                            "extra": { "executiveTitle": "Customer services" } }],
                "nodes": [{ "id": "api-node", "zone": "z1", "x": 20, "y": 40, "title": "orders-api (k8s)", "sub": "Core", "type": "Service", "status": "Live",
                            "extra": { "executiveTitle": "Order processing", "executiveSummary": "Takes customer orders." } }],
                "edges": []
              }],
              "views": {}
            }
            """);

        var node = Assert.Single(Assert.Single(data.ViewOrder).Nodes);
        Assert.Equal("Order processing", node.ExecutiveTitle);
        Assert.Equal("Takes customer orders.", node.ExecutiveSummary);
        Assert.Equal("Customer services", Assert.Single(data.ViewOrder[0].Zones).ExecutiveTitle);

        // The executive export renders this view, so it must show the executive labels.
        var diagram = SystemMapSvgRenderer.RenderView(data, "overview", "Overview", "Overview", executiveMode: true);
        Assert.NotNull(diagram);
        Assert.Equal("Order processing", Assert.Single(Assert.Single(diagram.LegendZones).Entries).Title);
    }

    [Fact]
    public void ResolveExportViews_KeepsLegacyDbMigrationInItsOwnSlot_WhenEnvSqlIsAbsent()
    {
        const string migrationOnly = """
            {
              "views": {
                "dbmigration": { "id": "dbmigration", "title": "dbmigration",
                  "nodes": [{ "id": "mig-1", "zone": "z1", "x": 20, "y": 40, "title": "Schema move", "sub": "", "type": "Step", "status": "Live" }] }
              }
            }
            """;
        var onlyMigration = SystemMapLoader.ResolveExportViews(SystemMapLoader.ParseContent(migrationOnly));
        Assert.Null(onlyMigration.MainViewKey);
        Assert.Equal(0, onlyMigration.MainNodeCount);
        Assert.Equal("dbmigration", onlyMigration.SecondaryViewKey);
        Assert.Equal(1, onlyMigration.SecondaryNodeCount);

        // With another populated view, that view takes the main slot and dbmigration keeps the migration slot.
        var withOverview = SystemMapLoader.ResolveExportViews(SystemMapLoader.ParseContent("""
            {
              "views": {
                "dbmigration": { "id": "dbmigration", "title": "dbmigration",
                  "nodes": [{ "id": "mig-1", "zone": "z1", "x": 20, "y": 40, "title": "Schema move", "sub": "", "type": "Step", "status": "Live" }] },
                "overview": { "id": "overview", "title": "Overview",
                  "nodes": [{ "id": "svc-1", "zone": "z1", "x": 20, "y": 40, "title": "Orders API", "sub": "", "type": "Service", "status": "Live" }] }
              }
            }
            """));
        Assert.Equal("overview", withOverview.MainViewKey);
        Assert.Equal("dbmigration", withOverview.SecondaryViewKey);
    }

    [Fact]
    public async Task TaskPanel_ChoosingTheLinkedNodeAgain_KeepsIdentifiersThatContainColons()
    {
        // View slugs and node ids may contain ':' (TryNormalizeMapIdentifier allows [A-Za-z0-9._:-]).
        using var factory = new SqliteTestFactory();
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var seeded = new TaskItem
            {
                Name = "Linked task",
                Feature = new Feature { Name = "F", Project = new Project { Name = "P" } },
                SystemMapViewSlug = "env:",
                SystemMapNodeId = "db"
            };
            db.Tasks.Add(seeded);
            await db.SaveChangesAsync();
            taskId = seeded.Id;
        }

        const System.Reflection.BindingFlags privateMembers = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        await using var panel = new KanbanFlow.Components.Shared.TaskDetailPanel();
        typeof(KanbanFlow.Components.Shared.TaskDetailPanel).GetProperty("TaskSvc", privateMembers)!.SetValue(panel, new TaskService(factory));
        TaskItem loaded;
        await using (var db = factory.CreateDbContext())
            loaded = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        ParameterView.FromDictionary(new Dictionary<string, object?> { ["Task"] = loaded }).SetParameterProperties(panel);
        // "env" / ":db" is what a split at the first "::" of "env:::db" would produce.
        typeof(KanbanFlow.Components.Shared.TaskDetailPanel).GetField("studioCatalog", privateMembers)!.SetValue(panel,
            new StudioCatalogResult(true, "sys", "System", "env:",
            [
                new StudioNodeOption("env:", "Environments", "db", "Database", "", "z1", "Store", "Live"),
                new StudioNodeOption("env", "Environment", ":db", "Decoy", "", "z1", "Store", "Live")
            ], null));

        // The dropdown renders the linked node as selected; choosing that option again keeps the same link.
        var selected = (string)typeof(KanbanFlow.Components.Shared.TaskDetailPanel)
            .GetProperty("SelectedSystemMapCompositeKey", privateMembers)!.GetValue(panel)!;
        Assert.False(string.IsNullOrEmpty(selected));
        await (Task)typeof(KanbanFlow.Components.Shared.TaskDetailPanel)
            .GetMethod("OnSystemMapSelectChanged", privateMembers)!.Invoke(panel, [new ChangeEventArgs { Value = selected }])!;

        await using var verify = factory.CreateDbContext();
        var stored = await verify.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        Assert.Equal("env:", stored.SystemMapViewSlug);
        Assert.Equal("db", stored.SystemMapNodeId);
    }

    [Fact]
    public async Task LoadNodeCatalogAsync_ResolvesViewsDictionaryAndManagedUploadFallback()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var stubApp = builder.Build();
        stubApp.MapGet("/api/systems/{slug}/bundle", (string slug) => new
        {
            slug,
            title = "Split Views Bundle",
            defaultViewSlug = "arch",
            viewOrder = new[]
            {
                new { id = "arch", title = "Architecture", tabLabel = "Arch", nodes = Array.Empty<object>() }
            },
            views = new Dictionary<string, object>
            {
                ["arch"] = new
                {
                    id = "arch",
                    title = "Architecture Graph",
                    tabLabel = "Architecture",
                    nodes = new[] { new { id = "gw-node", zone = "edge", title = "Gateway", sub = "Envoy", type = "Proxy", status = "Live" } }
                }
            }
        });
        await stubApp.StartAsync();

        var studioUrl = stubApp.Urls.Single();
        var loader = new SystemMapLoader(httpClientFactory: new StubHttpClientFactory());
        var resolvedCatalog = await loader.LoadNodeCatalogAsync(new Project
        {
            Id = 51,
            Name = "Split Views Project",
            SystemMapStudioUrl = studioUrl,
            SystemMapSlug = "split-sys"
        });
        Assert.True(resolvedCatalog.Success);
        var gwOption = Assert.Single(resolvedCatalog.Nodes);
        Assert.Equal("gw-node", gwOption.NodeId);
        Assert.Equal("arch", gwOption.ViewSlug);

        // Uploaded managed map asset works for catalog discovery when Studio is offline / omitted
        var tempRoot = Path.Combine(Path.GetTempPath(), $"kanbanflow-catalog-upload-{Guid.NewGuid():N}");
        try
        {
            var storage = new ProjectDocAssetStorage(tempRoot);
            var mapJson = """
                {
                  "defaultViewSlug": "overview",
                  "views": {
                    "overview": {
                      "id": "overview",
                      "title": "Uploaded Architecture",
                      "tabLabel": "Overview",
                      "worldW": 800,
                      "worldH": 400,
                      "zones": [{ "id": "z1", "title": "Core", "sub": "", "x": 10, "y": 10, "w": 300, "h": 150, "accent": "#2563eb" }],
                      "nodes": [{ "id": "uploaded-node", "zone": "z1", "x": 20, "y": 40, "title": "Uploaded Service", "sub": "Local", "type": "Service", "status": "Live" }],
                      "edges": []
                    }
                  }
                }
                """;
            await using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(mapJson)))
            {
                await storage.SaveAsync(88, "data/uploaded-map-data.json", ms);
            }

            var fallbackLoader = new SystemMapLoader(managedAssetStorage: storage, httpClientFactory: new StubHttpClientFactory());
            var fallbackCatalog = await fallbackLoader.LoadNodeCatalogAsync(new Project
            {
                Id = 88,
                Name = "Uploaded Map Only",
                SystemMapStudioUrl = "http://127.0.0.1:1",
                SystemMapSlug = "offline-sys"
            });
            Assert.True(fallbackCatalog.Success);
            var uploadedOpt = Assert.Single(fallbackCatalog.Nodes);
            Assert.Equal("uploaded-node", uploadedOpt.NodeId);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class NoopPdfRenderer : IHeadlessPdfRenderer
    {
        public (bool Available, string? EngineName) DetectBrowserEngine() => (false, null);

        public Task<byte[]> RenderHtmlToPdfAsync(string htmlContent, CancellationToken ct = default)
            => throw new NotSupportedException();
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
