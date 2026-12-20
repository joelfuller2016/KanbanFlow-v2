using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace KanbanFlow.Tests;

public sealed class McpServerInstructionsTests
{
    [Fact]
    public void KanbanMcpGuide_CoversAllFeaturesAndRejectsUnknownTopics()
    {
        Assert.Contains("list_projects", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("get_project_context", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("list_project_docs", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("sync_project", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("get_workspace_capabilities", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("workflow_command", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("create_idea", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("search_nodes", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("get_kanbanflow_guide", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("### Overview", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("kanbanflow://docs/", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("ReadinessPolicy", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("approve_task_plan", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("get_step_context", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("Unestimated", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("any move into `InProgress` from `Backlog`, `Todo`, `Review` or `Done`", KanbanMcpGuide.ServerInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain("five fields", KanbanMcpGuide.ServerInstructions, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("app", KanbanMcpGuide.AvailableTopics);
        Assert.Contains("planning", KanbanMcpGuide.AvailableTopics);
        Assert.Contains("tasks", KanbanMcpGuide.AvailableTopics);

        var full = KanbanMcpGuide.GetGuide();
        foreach (var topic in KanbanMcpGuide.AvailableTopics)
        {
            var section = KanbanMcpGuide.GetGuide(topic);
            Assert.False(string.IsNullOrWhiteSpace(section));
            if (topic != "all")
                Assert.Contains(section, full, StringComparison.Ordinal);
        }

        var ex = Assert.Throws<McpException>(() => KanbanMcpGuide.GetGuide("nonexistent-topic"));
        Assert.Contains("Valid topics", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpMcpEndpoint_SendsInstructions_Resources_AndGuideToolOnConnect()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartMcpEndpointAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // 1. initialize returns ServerInstructions + resources capability automatically to any connecting AI
        var initJson = await PostMcpAsync(client, new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-03-26",
                capabilities = new { },
                clientInfo = new { name = "new-ai-client", version = "1.0" }
            }
        });

        var initResult = initJson.GetProperty("result");
        Assert.True(initResult.GetProperty("capabilities").TryGetProperty("resources", out _));
        Assert.True(initResult.GetProperty("capabilities").TryGetProperty("tools", out _));

        var instructions = initResult.GetProperty("instructions").GetString();
        Assert.NotNull(instructions);
        Assert.Contains("list_projects", instructions, StringComparison.Ordinal);
        Assert.Contains("get_project_context", instructions, StringComparison.Ordinal);
        Assert.Contains("list_acceptance_criteria", instructions, StringComparison.Ordinal);
        Assert.Contains("create_project_doc", instructions, StringComparison.Ordinal);
        Assert.Contains("sync_project", instructions, StringComparison.Ordinal);
        Assert.Contains("get_workspace_capabilities", instructions, StringComparison.Ordinal);
        Assert.Contains("workflow_command", instructions, StringComparison.Ordinal);
        Assert.Contains("search_nodes", instructions, StringComparison.Ordinal);
        Assert.Contains("Alex Rivera", instructions, StringComparison.Ordinal);
        Assert.Contains("ReadinessPolicy", instructions, StringComparison.Ordinal);
        Assert.Contains("approve_task_plan", instructions, StringComparison.Ordinal);
        Assert.Contains("get_step_context", instructions, StringComparison.Ordinal);

        // 2. resources/list and resources/templates/list advertise kanbanflow://guide and kanbanflow://docs/* resources
        var resourcesList = await PostMcpAsync(client, new { jsonrpc = "2.0", id = 2, method = "resources/list", @params = new { } });
        var resources = resourcesList.GetProperty("result").GetProperty("resources").EnumerateArray().ToList();
        Assert.Contains(resources, r => r.GetProperty("uri").GetString() == "kanbanflow://guide");
        Assert.Contains(resources, r => r.GetProperty("uri").GetString() == "kanbanflow://docs/app");
        Assert.Contains(resources, r => r.GetProperty("uri").GetString() == "kanbanflow://docs/tasks");
        Assert.Contains(resources, r => r.GetProperty("uri").GetString() == "kanbanflow://docs/planning");

        var templatesList = await PostMcpAsync(client, new { jsonrpc = "2.0", id = 3, method = "resources/templates/list", @params = new { } });
        var templates = templatesList.GetProperty("result").GetProperty("resourceTemplates").EnumerateArray().ToList();
        Assert.Contains(templates, t => t.GetProperty("uriTemplate").GetString() == "kanbanflow://guide/{topic}");

        // 3. resources/read returns Markdown guide text
        var readGuide = await PostMcpAsync(client, new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "resources/read",
            @params = new { uri = "kanbanflow://guide" }
        });
        var guideText = readGuide.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
        Assert.NotNull(guideText);
        Assert.Contains("# KanbanFlow MCP Server Guide", guideText, StringComparison.Ordinal);
        Assert.Contains("Human Attribution", guideText, StringComparison.Ordinal);

        var readWikiTopic = await PostMcpAsync(client, new
        {
            jsonrpc = "2.0",
            id = 5,
            method = "resources/read",
            @params = new { uri = "kanbanflow://guide/wiki" }
        });
        var wikiTopicText = readWikiTopic.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
        Assert.NotNull(wikiTopicText);
        Assert.Contains("outline format", wikiTopicText, StringComparison.Ordinal);
        Assert.Contains("/api/projects/{projectId}/docs/assets/", wikiTopicText, StringComparison.Ordinal);

        // 4. tools/call get_kanbanflow_guide works via HTTP /mcp
        var toolCall = await PostMcpAsync(client, new
        {
            jsonrpc = "2.0",
            id = 6,
            method = "tools/call",
            @params = new { name = "get_kanbanflow_guide", arguments = new { topic = "wiki" } }
        });
        var payloadText = toolCall.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
        Assert.NotNull(payloadText);
        using var parsedPayload = JsonDocument.Parse(payloadText);
        Assert.Equal("wiki", parsedPayload.RootElement.GetProperty("topic").GetString());
        Assert.Contains("isFolder", parsedPayload.RootElement.GetProperty("guide").GetString(), StringComparison.Ordinal);

        // 5. Dedicated documentation resources and tool topics (app, tasks, planning)
        var readDocsApp = await PostMcpAsync(client, new { jsonrpc = "2.0", id = 7, method = "resources/read", @params = new { uri = "kanbanflow://docs/app" } });
        var docsAppText = readDocsApp.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
        Assert.NotNull(docsAppText);
        Assert.Contains("Task-as-Folder", docsAppText, StringComparison.Ordinal);

        var readDocsTasks = await PostMcpAsync(client, new { jsonrpc = "2.0", id = 8, method = "resources/read", @params = new { uri = "kanbanflow://docs/tasks" } });
        var docsTasksText = readDocsTasks.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
        Assert.NotNull(docsTasksText);
        Assert.Contains("### Overview", docsTasksText, StringComparison.Ordinal);
        Assert.Contains("### Technical Details & Workflow", docsTasksText, StringComparison.Ordinal);
        Assert.Contains("impact", docsTasksText, StringComparison.Ordinal);
        Assert.Contains("planReference", docsTasksText, StringComparison.Ordinal);

        var readDocsPlanning = await PostMcpAsync(client, new { jsonrpc = "2.0", id = 9, method = "resources/read", @params = new { uri = "kanbanflow://docs/planning" } });
        var docsPlanningText = readDocsPlanning.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
        Assert.NotNull(docsPlanningText);
        Assert.Contains("Project Charter", docsPlanningText, StringComparison.Ordinal);
        Assert.Contains("Executive Export", docsPlanningText, StringComparison.Ordinal);
        Assert.Contains("ReadinessPolicy", docsPlanningText, StringComparison.Ordinal);

        foreach (var docTopic in new[] { "app", "tasks", "planning" })
        {
            var topicCall = await PostMcpAsync(client, new
            {
                jsonrpc = "2.0",
                id = 10,
                method = "tools/call",
                @params = new { name = "get_kanbanflow_guide", arguments = new { topic = docTopic } }
            });
            var topicPayloadText = topicCall.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
            Assert.NotNull(topicPayloadText);
            using var topicJson = JsonDocument.Parse(topicPayloadText);
            Assert.Equal(docTopic, topicJson.RootElement.GetProperty("topic").GetString());
        }
    }

    private static async Task<JsonElement> PostMcpAsync(HttpClient client, object rpcRequest)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Content = new StringContent(JsonSerializer.Serialize(rpcRequest), Encoding.UTF8, "application/json");

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var raw = await resp.Content.ReadAsStringAsync();
        var dataLine = raw
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
        var json = dataLine is not null ? dataLine["data:".Length..].TrimStart() : raw;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static async Task<WebApplication> StartMcpEndpointAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<ITaskQueryService, TaskQueryService>();
        builder.Services.AddScoped<ITaskDependencyService, TaskDependencyService>();
        builder.Services.AddScoped<IIdeaService, IdeaService>();
        builder.Services.AddScoped<IMemoryService, MemoryService>();
        builder.Services.AddScoped<IExternalWorkItemService, ExternalWorkItemService>();
        builder.Services.AddSingleton<IProjectSyncService>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<IMemorySearch>(_ => throw new NotSupportedException());
        builder.Services.AddMcpServer(options =>
            {
                options.ServerInstructions = KanbanMcpGuide.ServerInstructions;
            })
            .WithHttpTransport(options => options.Stateless = true)
            .WithToolsFromAssembly(typeof(KanbanMcpGuide).Assembly)
            .WithResourcesFromAssembly(typeof(KanbanMcpGuide).Assembly)
            .WithRequestFilters(filters => filters.AddCallToolFilter(
                IdeaWorkspaceMcpArgumentValidation.RejectUnknownArguments));

        var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return app;
    }
}
