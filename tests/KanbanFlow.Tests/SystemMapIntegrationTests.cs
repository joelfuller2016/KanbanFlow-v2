using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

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

        // A project URL that only repeats the server's configured URL still sends the browser to the public URL.
        Assert.Equal("https://systemmap.example.test", SystemMapSourceHelper.ResolveBrowserStudioUrl("http://127.0.0.1:5199/", config));

        // Linking a system found at either configured address stores no project URL, so the configured
        // server and browser addresses both keep applying. Any other address becomes the project's own.
        Assert.Null(SystemMapSourceHelper.ProjectStudioUrlForLink("http://127.0.0.1:5199", config));
        Assert.Null(SystemMapSourceHelper.ProjectStudioUrlForLink("https://SYSTEMMAP.example.test", config));
        Assert.Equal("http://127.0.0.1:5131", SystemMapSourceHelper.ProjectStudioUrlForLink("http://127.0.0.1:5131", config));
        Assert.Equal("http://127.0.0.1:5199",
            SystemMapSourceHelper.ProjectStudioUrlForLink("http://127.0.0.1:5199", new ConfigurationBuilder().Build()));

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
    public void Export_SkipsNodesWithNoIdOrARepeatedId_InsteadOfFailing()
    {
        // Any populated Studio view can now be the export's main diagram, and a Studio bundle is
        // outside input: an id-less node or zone, or a repeated node id, must not fail the export.
        var data = SystemMapLoader.ParseContent("""
            {
              "viewOrder": [{
                "id": "overview", "title": "Overview", "worldW": 800, "worldH": 400,
                "zones": [{ "title": "Zone with no id", "sub": "", "x": 0, "y": 0, "w": 100, "h": 100, "accent": "#64748b" },
                          { "id": "z1", "title": "Core tier", "sub": "", "x": 10, "y": 10, "w": 300, "h": 150, "accent": "#2563eb" }],
                "nodes": [{ "zone": "z1", "x": 20, "y": 40, "title": "Node with no id", "sub": "", "type": "Service", "status": "Live" },
                          { "id": "orders-api", "zone": "z1", "x": 60, "y": 40, "title": "Orders API", "sub": "", "type": "Service", "status": "Live" },
                          { "id": "ORDERS-API", "zone": "z1", "x": 100, "y": 40, "title": "Repeated id", "sub": "", "type": "Service", "status": "Live" }],
                "edges": [{ "from": "orders-api", "to": "missing-node", "type": "http" }]
              }],
              "views": {}
            }
            """);

        var selection = SystemMapLoader.ResolveExportViews(data);
        Assert.Equal("overview", selection.MainViewKey);
        Assert.Equal(1, selection.MainNodeCount);

        var diagram = SystemMapSvgRenderer.RenderView(data, "overview", "Overview", "Architecture");
        Assert.NotNull(diagram);
        Assert.Equal(1, diagram.NodeCount);
        Assert.Contains("Orders API", diagram.SvgMarkup, StringComparison.Ordinal);
        Assert.DoesNotContain("Repeated id", diagram.SvgMarkup, StringComparison.Ordinal);
        Assert.DoesNotContain("Node with no id", diagram.SvgMarkup, StringComparison.Ordinal);

        // A view whose nodes all lack an id has nothing to draw, so it is not picked at all.
        var noIds = SystemMapLoader.ResolveExportViews(SystemMapLoader.ParseContent("""
            { "views": { "overview": { "id": "overview", "title": "Overview",
                "nodes": [{ "zone": "z1", "x": 20, "y": 40, "title": "Node with no id", "sub": "", "type": "Service", "status": "Live" }] } } }
            """));
        Assert.Null(noIds.MainViewKey);
        Assert.Equal(0, noIds.MainNodeCount);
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
    public async Task OpeningDetailsFromThePills_LoadsTheNodeCatalog()
    {
        // Details opens from its toggle, the Blocked/Deps pill and the Effort readiness pill. Each must
        // load the System Map node catalog, or the node dropdown stays empty until an unrelated re-render.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var studio = builder.Build();
        studio.MapGet("/api/systems/{slug}/bundle", (string slug) => new
        {
            slug,
            title = "Pill Bundle",
            defaultViewSlug = "arch",
            views = new Dictionary<string, object>
            {
                ["arch"] = new
                {
                    id = "arch",
                    title = "Architecture",
                    nodes = new[] { new { id = "gw-node", zone = "edge", title = "Gateway", sub = "Envoy", type = "Proxy", status = "Live" } }
                }
            }
        });
        await studio.StartAsync();
        var project = new Project { Id = 52, Name = "Pill Project", SystemMapStudioUrl = studio.Urls.Single(), SystemMapSlug = "pill-sys" };

        var openers = new (string Name, Func<TaskDetailPanel, Task> Open)[]
        {
            ("Blocked/Deps pill", panel => InvokePrivateAsync(panel, "ExpandDetailsAsync")),
            ("Effort readiness pill", panel => (Task)typeof(TaskDetailPanel)
                .GetMethod("OnReadinessPillClickAsync", PrivateMembers)!.Invoke(panel, ["effort"])!)
        };
        foreach (var (name, open) in openers)
        {
            await using var panel = new TaskDetailPanel();
            typeof(TaskDetailPanel).GetProperty("MapLoader", PrivateMembers)!
                .SetValue(panel, new SystemMapLoader(httpClientFactory: new StubHttpClientFactory()));
            typeof(TaskDetailPanel).GetProperty("Configuration", PrivateMembers)!
                .SetValue(panel, new ConfigurationBuilder().Build());
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(TaskDetailPanel.Task)] = new TaskItem { Id = 7, Name = "Blocked task" },
                [nameof(TaskDetailPanel.Project)] = project
            }).SetParameterProperties(panel);

            await open(panel);

            Assert.True(GetField<bool>(panel, "detailsExpanded"), name);
            var catalog = GetField<StudioCatalogResult?>(panel, "studioCatalog");
            Assert.True(catalog is { Success: true }, $"{name}: the node catalog was not loaded");
            Assert.Equal("gw-node", Assert.Single(catalog!.Nodes).NodeId);
        }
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

    // ── Audit trail: a link change leaves an ActivityEvent holding the link before and after ──

    [Theory]
    [InlineData(true, "SystemMapLink")]
    [InlineData(false, "SystemMapViewSlug, SystemMapNodeId")]
    public async Task TaskService_CreatingWithALinkAndClearingIt_EachLeaveAnActivityEventWithTheLinkValues(
        bool clearWithFlag, string auditedFields)
    {
        using var factory = new SqliteTestFactory();
        var featureId = SeedFeature(factory);
        var svc = new TaskService(factory);

        var created = await svc.CreateAsync(new TaskCreate(
            featureId,
            "Linked on create",
            SystemMapViewSlug: "overview",
            SystemMapNodeId: "api-svc"), actor: "map-auditor");

        await using (var db = factory.CreateDbContext())
        {
            var createdEvent = Assert.Single(await TaskEventsAsync(db, created.Id));
            Assert.Equal("TaskCreated", createdEvent.EventType);
            Assert.Equal("map-auditor", createdEvent.Actor);
            Assert.Null(createdEvent.BeforeJson);
            AssertAuditedLink(createdEvent.AfterJson, "overview", "api-svc");
        }

        // The two ways a caller clears a link: the explicit flag, and an empty node id.
        var cleared = await svc.UpdateAsync(
            created.Id,
            clearWithFlag ? new TaskUpdate(ClearSystemMapLink: true) : new TaskUpdate(SystemMapNodeId: ""),
            actor: "map-auditor");
        Assert.Null(cleared.SystemMapViewSlug);
        Assert.Null(cleared.SystemMapNodeId);

        await using (var db = factory.CreateDbContext())
        {
            var events = await TaskEventsAsync(db, created.Id);
            Assert.Equal(2, events.Count);
            var clearEvent = events[1];
            Assert.Equal("TaskUpdated", clearEvent.EventType);
            Assert.Equal("map-auditor", clearEvent.Actor);
            Assert.Equal($"Task 'Linked on create' updated: {auditedFields}", clearEvent.Message);
            AssertAuditedLink(clearEvent.BeforeJson, "overview", "api-svc");
            AssertAuditedLink(clearEvent.AfterJson, null, null);

            var note = await db.TaskComments.AsNoTracking()
                .Where(c => c.TaskItemId == created.Id)
                .OrderByDescending(c => c.Id)
                .FirstAsync();
            Assert.Equal($"Updated: {auditedFields}", note.Text);
        }
    }

    [Fact]
    public async Task Rest_CreatingWithALinkAndClearingIt_EachLeaveAnActivityEventWithTheLinkValues()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, featureId) = await SeedStudioProjectAsync(factory);
        await using var app = await StartMinimalApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var createRes = await client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "Audit the gateway link",
            actor = "rest-auditor",
            systemMapViewSlug = "overview",
            systemMapNodeId = "api-svc"
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var taskId = (await createRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        using var clearRes = await client.PutAsJsonAsync($"/api/tasks/{taskId}", new
        {
            name = "Audit the gateway link",
            actor = "rest-auditor",
            clearSystemMapLink = true
        });
        Assert.Equal(HttpStatusCode.OK, clearRes.StatusCode);

        await using var db = factory.CreateDbContext();
        Assert.Collection(await TaskEventsAsync(db, taskId),
            createdEvent =>
            {
                Assert.Equal("TaskCreated", createdEvent.EventType);
                Assert.Equal("rest-auditor", createdEvent.Actor);
                Assert.Null(createdEvent.BeforeJson);
                AssertAuditedLink(createdEvent.AfterJson, "overview", "api-svc");
            },
            clearEvent =>
            {
                Assert.Equal("TaskUpdated", clearEvent.EventType);
                Assert.Equal("rest-auditor", clearEvent.Actor);
                Assert.Equal("Task 'Audit the gateway link' updated: SystemMapLink", clearEvent.Message);
                AssertAuditedLink(clearEvent.BeforeJson, "overview", "api-svc");
                AssertAuditedLink(clearEvent.AfterJson, null, null);
            });
    }

    // ── Map view: a repeated "View on Map" re-applies its target (FocusRequestId) ──

    [Fact]
    public async Task SystemMapView_RepeatedJumpToTheSameNode_ReappliesIt_WhileAnUnchangedRequestKeepsTheUsersNode()
    {
        var project = new Project
        {
            Id = 7,
            Name = "Studio Connected Project",
            SystemMapStudioUrl = "http://127.0.0.1:5131",
            SystemMapSlug = "demo-sys"
        };
        var activator = new RecordingComponentActivator();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<NavigationManager>(new LocalNavigationManager())
            .AddSingleton<IJSRuntime>(new StaticRenderJsRuntime())
            .AddSingleton(new SystemMapLoader(httpClientFactory: new StubHttpClientFactory()))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            // ProjectView's first "View on Map" for overview/api-svc.
            var root = renderer.BeginRenderingComponent<ProjectSystemMapView>(MapTarget(project, "overview", "api-svc", focusRequestId: 1));
            await root.QuiescenceTask;
            var map = Assert.Single(activator.Created.OfType<ProjectSystemMapView>());
            AssertMapFocus(root, "overview", "api-svc");

            // The user focuses another node from the linked-tickets drawer.
            typeof(ProjectSystemMapView).GetMethod("FocusNode", PrivateMembers)!.Invoke(map, ["data-layer", "orders-db"]);

            // ProjectView re-renders for another reason and passes the same target and token: no reset.
            await map.SetParametersAsync(MapTarget(project, "overview", "api-svc", focusRequestId: 1));
            AssertMapFocus(root, "data-layer", "orders-db");

            // "View on Map" again for the same node: same target, new token. The map returns to it.
            await map.SetParametersAsync(MapTarget(project, "overview", "api-svc", focusRequestId: 2));
            AssertMapFocus(root, "overview", "api-svc");

            // The same holds when the embedded Studio reports the user's move.
            await map.OnSystemMapNodeSelected("data-layer", "orders-db");
            AssertMapFocus(root, "data-layer", "orders-db");
            await map.SetParametersAsync(MapTarget(project, "overview", "api-svc", focusRequestId: 2));
            AssertMapFocus(root, "data-layer", "orders-db");
            await map.SetParametersAsync(MapTarget(project, "overview", "api-svc", focusRequestId: 3));
            AssertMapFocus(root, "overview", "api-svc");
        });
    }

    // ── Task panel: the "Save link" input guards ──

    [Fact]
    public async Task TaskPanel_SaveLink_WithAViewSlugButNoNodeId_ShowsTheGuardMessage_AndPersistsNothing()
    {
        using var factory = new SqliteTestFactory();
        var seeded = await SeedLinkedTaskAsync(factory);
        var seededUpdatedAt = seeded.UpdatedAt;
        var notifications = 0;
        await using var panel = CreateLinkPanel(factory, seeded, () => notifications++);

        // The user types a view slug, leaves the node id empty and presses "Save link".
        SetField(panel, "sysMapViewInput", "data-layer");
        SetField(panel, "sysMapNodeInput", "");
        await InvokePrivateAsync(panel, "SaveSystemMapInputsAsync");

        Assert.Equal("Node ID is required when View slug is set.", GetField<string?>(panel, "sysMapError"));
        Assert.Equal(0, notifications);
        Assert.Equal("overview", panel.Task!.SystemMapViewSlug);
        Assert.Equal("api-svc", panel.Task.SystemMapNodeId);
        await AssertStoredLinkUntouchedAsync(factory, seeded.Id, seededUpdatedAt);
    }

    [Theory]
    [InlineData("overview", "api svc", "SystemMapNodeId")]
    [InlineData("overview", "api!svc", "SystemMapNodeId")]
    [InlineData("data!layer", "orders-db", "SystemMapViewSlug")]
    public async Task TaskPanel_SaveLink_WithADisallowedCharacter_ShowsTheValidatorMessage_AndPersistsNothing(
        string viewInput, string nodeInput, string refusedField)
    {
        var refusedValue = refusedField == "SystemMapNodeId" ? nodeInput : viewInput;
        Assert.False(SystemMapSourceHelper.TryNormalizeMapIdentifier(refusedValue, refusedField, out _, out var validatorMessage));

        using var factory = new SqliteTestFactory();
        var seeded = await SeedLinkedTaskAsync(factory);
        var seededUpdatedAt = seeded.UpdatedAt;
        var notifications = 0;
        await using var panel = CreateLinkPanel(factory, seeded, () => notifications++);

        SetField(panel, "sysMapViewInput", viewInput);
        SetField(panel, "sysMapNodeInput", nodeInput);
        await InvokePrivateAsync(panel, "SaveSystemMapInputsAsync");

        Assert.Equal(validatorMessage, GetField<string?>(panel, "sysMapError"));
        Assert.False(GetField<bool>(panel, "sysMapSaving"));
        Assert.Equal(0, notifications);
        Assert.Equal("overview", panel.Task!.SystemMapViewSlug);
        Assert.Equal("api-svc", panel.Task.SystemMapNodeId);
        await AssertStoredLinkUntouchedAsync(factory, seeded.Id, seededUpdatedAt);
    }

    // ── REST error paths: 404 for an unknown project, 422 for an invalid identifier ──

    [Fact]
    public async Task RestSummary_ForAnUnknownProject_Returns404FromTheHandler()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, _) = await SeedStudioProjectAsync(factory);
        await using var app = await StartMinimalApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // The route answers for a known project, so the 404 below cannot come from an unmatched route.
        using var known = await client.GetAsync($"/api/projects/{projectId}/system-map/summary");
        Assert.Equal(HttpStatusCode.OK, known.StatusCode);

        var unknownId = projectId + 1000;
        using var missing = await client.GetAsync($"/api/projects/{unknownId}/system-map/summary");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var body = await missing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal($"Project {unknownId} not found.", body.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("overview", "api svc", "SystemMapNodeId")]
    [InlineData("overview", "api!svc", "SystemMapNodeId")]
    [InlineData("data!layer", "orders-db", "SystemMapViewSlug")]
    public async Task RestTaskUpdate_WithAnInvalidSystemMapIdentifier_Returns422_AndChangesNothing(
        string viewSlug, string nodeId, string refusedField)
    {
        var refusedValue = refusedField == "SystemMapNodeId" ? nodeId : viewSlug;
        Assert.False(SystemMapSourceHelper.TryNormalizeMapIdentifier(refusedValue, refusedField, out _, out var validatorMessage));

        using var factory = new SqliteFileTestFactory();
        var (_, featureId) = await SeedStudioProjectAsync(factory);
        TaskItem before;
        await using (var db = factory.CreateDbContext())
        {
            var seeded = new TaskItem
            {
                FeatureId = featureId,
                Name = "Harden API Gateway",
                SystemMapViewSlug = "overview",
                SystemMapNodeId = "api-svc"
            };
            db.Tasks.Add(seeded);
            await db.SaveChangesAsync();
            before = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == seeded.Id);
        }

        await using var app = await StartMinimalApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // A valid rename rides along, so "changes nothing" also covers the field that was not refused.
        using var res = await client.PutAsJsonAsync($"/api/tasks/{before.Id}", new
        {
            name = "Renamed by a refused request",
            actor = "rest-tester",
            systemMapViewSlug = viewSlug,
            systemMapNodeId = nodeId
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(validatorMessage, body.GetProperty("message").GetString());

        await using var verify = factory.CreateDbContext();
        var stored = await verify.Tasks.AsNoTracking().SingleAsync(t => t.Id == before.Id);
        Assert.Equal("Harden API Gateway", stored.Name);
        Assert.Equal("overview", stored.SystemMapViewSlug);
        Assert.Equal("api-svc", stored.SystemMapNodeId);
        Assert.Equal(before.UpdatedAt, stored.UpdatedAt);
        Assert.Empty(await verify.ActivityEvents.AsNoTracking().ToListAsync());
        Assert.Empty(await verify.TaskComments.AsNoTracking().ToListAsync());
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

    private const BindingFlags PrivateMembers = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T GetField<T>(object target, string name) => (T)target.GetType().GetField(name, PrivateMembers)!.GetValue(target)!;
    private static void SetField(object target, string name, object? value) => target.GetType().GetField(name, PrivateMembers)!.SetValue(target, value);
    private static Task InvokePrivateAsync(object target, string name) => (Task)target.GetType().GetMethod(name, PrivateMembers)!.Invoke(target, null)!;

    private static Task<List<ActivityEvent>> TaskEventsAsync(AppDbContext db, int taskId) =>
        db.ActivityEvents.AsNoTracking()
            .Where(e => e.EntityType == "Task" && e.EntityId == taskId)
            .OrderBy(e => e.Id)
            .ToListAsync();

    private static void AssertAuditedLink(string? snapshotJson, string? viewSlug, string? nodeId)
    {
        Assert.NotNull(snapshotJson);
        using var snapshot = JsonDocument.Parse(snapshotJson);
        Assert.Equal(viewSlug, snapshot.RootElement.GetProperty("systemMapViewSlug").GetString());
        Assert.Equal(nodeId, snapshot.RootElement.GetProperty("systemMapNodeId").GetString());
    }

    private static async Task<(int ProjectId, int FeatureId)> SeedStudioProjectAsync(SqliteFileTestFactory factory)
    {
        await using var db = factory.CreateDbContext();
        var project = new Project
        {
            Name = "Studio Connected Project",
            SystemMapStudioUrl = "http://127.0.0.1:5131",
            SystemMapSlug = "demo-sys"
        };
        var feature = new Feature { Project = project, Name = "Core Architecture" };
        db.AddRange(project, feature);
        await db.SaveChangesAsync();
        return (project.Id, feature.Id);
    }

    private static async Task<TaskItem> SeedLinkedTaskAsync(SqliteTestFactory factory)
    {
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var task = new TaskItem
            {
                Name = "Harden API Gateway",
                Feature = new Feature { Name = "Core Architecture", Project = new Project { Name = "Studio Connected Project" } },
                SystemMapViewSlug = "overview",
                SystemMapNodeId = "api-svc"
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }
        await using var read = factory.CreateDbContext();
        return await read.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
    }

    // No bUnit here: wire the real service and the parameters ProjectView passes, then invoke the
    // panel's own "Save link" handler.
    private static TaskDetailPanel CreateLinkPanel(SqliteTestFactory factory, TaskItem task, Action onTaskUpdated)
    {
        var panel = new TaskDetailPanel();
        typeof(TaskDetailPanel).GetProperty("TaskSvc", PrivateMembers)!.SetValue(panel, new TaskService(factory));
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(TaskDetailPanel.Task)] = task,
            [nameof(TaskDetailPanel.OnTaskUpdated)] = EventCallback.Factory.Create(new object(), onTaskUpdated)
        }).SetParameterProperties(panel);
        return panel;
    }

    private static async Task AssertStoredLinkUntouchedAsync(SqliteTestFactory factory, int taskId, DateTime updatedAt)
    {
        await using var db = factory.CreateDbContext();
        var stored = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        Assert.Equal("overview", stored.SystemMapViewSlug);
        Assert.Equal("api-svc", stored.SystemMapNodeId);
        Assert.Equal(updatedAt, stored.UpdatedAt);
        Assert.Empty(await db.ActivityEvents.AsNoTracking().ToListAsync());
        Assert.Empty(await db.TaskComments.AsNoTracking().ToListAsync());
    }

    private static ParameterView MapTarget(Project project, string viewSlug, string nodeId, int focusRequestId) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ProjectSystemMapView.Project)] = project,
            [nameof(ProjectSystemMapView.InitialViewSlug)] = viewSlug,
            [nameof(ProjectSystemMapView.InitialNodeId)] = nodeId,
            [nameof(ProjectSystemMapView.FocusRequestId)] = focusRequestId
        });

    // Reads the focus from what the user sees: the toolbar badge and the embedded Studio frame's URL.
    private static void AssertMapFocus(HtmlRootComponent root, string viewSlug, string nodeId)
    {
        var dom = new HtmlParser().ParseDocument("<!doctype html><body>" + root.ToHtmlString());
        Assert.Equal($"{viewSlug} / {nodeId}", dom.QuerySelector("[data-testid=project-system-map-focus-badge]")?.TextContent.Trim());
        var frameSrc = dom.QuerySelector("[data-testid=project-system-map-iframe]")?.GetAttribute("src");
        Assert.NotNull(frameSrc);
        Assert.EndsWith($"#/demo-sys/{viewSlug}?node={nodeId}", frameSrc, StringComparison.Ordinal);
    }

    // The framework still injects services into each instance; this only records them, so the test
    // can hand the root component new parameters the way its parent does.
    private sealed class RecordingComponentActivator : IComponentActivator
    {
        public List<IComponent> Created { get; } = [];

        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)Activator.CreateInstance(componentType)!;
            Created.Add(component);
            return component;
        }
    }

    private sealed class LocalNavigationManager : NavigationManager
    {
        public LocalNavigationManager() => Initialize("http://localhost/", "http://localhost/project/7?view=system-map");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    private sealed class StaticRenderJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => throw new InvalidOperationException("Static rendering cannot call JavaScript.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => throw new InvalidOperationException("Static rendering cannot call JavaScript.");
    }
}
