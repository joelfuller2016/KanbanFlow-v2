using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using KanbanFlow.Services.ExternalSync;
using KanbanFlow.Services.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class TaskReadinessEndpointTests
{
    private sealed class ReadinessHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _tempRoot;
        private int _mcpId = 1;

        private ReadinessHost(WebApplication app, HttpClient client, string tempRoot)
        {
            _app = app;
            Client = client;
            _tempRoot = tempRoot;
        }

        public HttpClient Client { get; }

        public static async Task<ReadinessHost> StartAsync(SqliteFileTestFactory factory)
        {
            var builder = WebApplication.CreateBuilder(
                new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var tempRoot = Path.Combine(Path.GetTempPath(), $"kf-readiness-host-{Guid.NewGuid():N}");
            var attachmentsRoot = Path.Combine(tempRoot, "attachments");
            var workspaceProjectsRoot = Path.Combine(tempRoot, "projects");
            Directory.CreateDirectory(attachmentsRoot);
            Directory.CreateDirectory(workspaceProjectsRoot);

            builder.Services.AddHttpContextAccessor();
            builder.Services.AddHttpClient();
            builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
            builder.Services.AddSingleton(new TaskAttachmentStorage(attachmentsRoot));
            builder.Services.AddSingleton(new ProjectDocAssetStorage(attachmentsRoot));
            builder.Services.AddSingleton(new WorkflowOptions { ProjectsRoot = workspaceProjectsRoot });
            builder.Services.AddScoped<WorkspaceService>();
            builder.Services.AddScoped<IWorkspaceService>(sp => sp.GetRequiredService<WorkspaceService>());
            builder.Services.AddScoped<ITaskService>(sp =>
            {
                var dbFactory = sp.GetRequiredService<IDbContextFactory<AppDbContext>>();
                var ttl = sp.GetRequiredService<ClaimTtlSetting>();
                return new TaskService(dbFactory, ttl.Value);
            });
            builder.Services.AddScoped<ITaskQueryService, TaskQueryService>();
            builder.Services.AddScoped<ITaskDependencyService, TaskDependencyService>();
            builder.Services.AddScoped<IIdeaService, IdeaService>();
            builder.Services.AddScoped<IMemoryService, MemoryService>();
            builder.Services.AddScoped<IExternalWorkItemService, ExternalWorkItemService>();
            builder.Services.AddSingleton<IMarkdownRenderer, MarkdownRenderer>();
            builder.Services.AddSingleton<SystemMapLoader>();
            builder.Services.AddSingleton<ProjectPlanReportBuilder>();
            builder.Services.AddSingleton<IHeadlessPdfRenderer, StubPdfRenderer>();
            builder.Services.AddScoped<ProjectPlanExportService>();

            builder.Services.AddSingleton<IProjectSyncService>(_ => throw new NotSupportedException());
            builder.Services.AddSingleton<ITaskResourceService>(_ => throw new NotSupportedException());
            builder.Services.AddSingleton<IMemorySearch>(_ => throw new NotSupportedException());

            builder.Services.AddMcpServer(options =>
                {
                    options.ServerInstructions = KanbanMcpGuide.ServerInstructions;
                })
                .WithHttpTransport(options => options.Stateless = true)
                .WithToolsFromAssembly(typeof(KanbanMcpGuide).Assembly);

            var app = builder.Build();
            try
            {
                using (var scope = app.Services.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    WorkflowSchema.EnsureTables(db);
                }

                app.MapApiEndpoints();
                app.MapWorkflowEndpoints();
                app.MapMcp("/mcp");
                await app.StartAsync();

                var address = app.Urls.First();
                return new ReadinessHost(
                    app,
                    new HttpClient { BaseAddress = new Uri(address) },
                    tempRoot);
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }

        public async Task<(bool IsError, string Text, JsonElement? Structured)> CallMcpToolAsync(string name, object args)
        {
            var id = Interlocked.Increment(ref _mcpId);
            using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp");
            req.Headers.Add("Accept", "application/json, text/event-stream");
            req.Headers.Add("MCP-Protocol-Version", "2025-06-18");
            req.Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id,
                method = "tools/call",
                @params = new { name, arguments = args }
            });

            using var resp = await Client.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            var raw = await resp.Content.ReadAsStringAsync();
            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;

            JsonElement message = default;
            if (mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                        continue;
                    using var doc = JsonDocument.Parse(line[5..].Trim());
                    if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.GetInt32() == id)
                    {
                        message = doc.RootElement.Clone();
                        break;
                    }
                }
            }
            else
            {
                using var doc = JsonDocument.Parse(raw);
                message = doc.RootElement.Clone();
            }

            Assert.True(message.ValueKind == JsonValueKind.Object, $"Unexpected MCP response for {name}: {raw}");
            var result = message.GetProperty("result");
            var isError = result.TryGetProperty("isError", out var errProp) && errProp.GetBoolean();
            var text = result.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
            JsonElement? structured = null;
            if (!isError && text.TrimStart().StartsWith("{", StringComparison.Ordinal))
            {
                using var parsed = JsonDocument.Parse(text);
                structured = parsed.RootElement.Clone();
            }
            return (isError, text, structured);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            try
            {
                if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup races on Windows file handles.
            }
        }
    }

    private sealed class StubPdfRenderer : IHeadlessPdfRenderer
    {
        public (bool Available, string? EngineName) DetectBrowserEngine() => (false, null);

        public Task<byte[]> RenderHtmlToPdfAsync(string htmlContent, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage resp)
    {
        var text = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static async Task<(int ProjectId, int FeatureId)> CreateProjectAndFeatureAsync(
        HttpClient client,
        string? readinessPolicy = null,
        string name = "Readiness Board")
    {
        using var projResp = await client.PostAsJsonAsync("/api/projects", new
        {
            name,
            readinessPolicy
        });
        Assert.Equal(HttpStatusCode.Created, projResp.StatusCode);
        var proj = await ReadJsonAsync(projResp);
        var projectId = proj.GetProperty("id").GetInt32();

        using var featResp = await client.PostAsJsonAsync($"/api/projects/{projectId}/features", new
        {
            name = "Phase 1"
        });
        Assert.Equal(HttpStatusCode.Created, featResp.StatusCode);
        var feat = await ReadJsonAsync(featResp);
        return (projectId, feat.GetProperty("id").GetInt32());
    }

    private static async Task<int> CreateTaskAsync(
        HttpClient client,
        int featureId,
        string name = "Sample Task",
        string status = "Todo",
        string? impact = null,
        string? plan = null,
        int? storyPoints = null)
    {
        using var resp = await client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name,
            status,
            impact,
            plan,
            storyPoints
        });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var json = await ReadJsonAsync(resp);
        return json.GetProperty("id").GetInt32();
    }

    private static async Task AssertNoStartSideEffectsAsync(SqliteFileTestFactory factory, int taskId)
    {
        await using var db = await factory.CreateDbContextAsync();
        Assert.Empty(await db.TaskComments
            .Where(c => c.TaskItemId == taskId
                        && (c.Type == CommentType.StatusChange || c.Type == CommentType.Verification))
            .ToListAsync());
        Assert.Empty(await db.ActivityEvents
            .Where(e => e.EntityType == "Task" && e.EntityId == taskId
                        && (e.EventType == "TaskStatusChanged" || e.EventType == "TaskStartOverridden"))
            .ToListAsync());
    }

    private static void AssertDefinitionOfReady422Payload(
        JsonElement body,
        int expectedTaskId,
        string expectedPolicy,
        params string[] expectedMissing)
    {
        Assert.Equal(expectedTaskId, body.GetProperty("taskId").GetInt32());
        Assert.Equal(expectedPolicy, body.GetProperty("policy").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
        var missing = body.GetProperty("missing").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(expectedMissing.Length, body.GetProperty("unmetCount").GetInt32());
        foreach (var key in expectedMissing)
            Assert.Contains(key, missing);
        var readiness = body.GetProperty("readiness");
        Assert.False(readiness.GetProperty("isReady").GetBoolean());
        Assert.Equal(expectedMissing.Length, readiness.GetProperty("unmetCount").GetInt32());
        // The nested readiness names its policy like the top level does (spec: "policy": "EnforceWithApproval").
        Assert.Equal(expectedPolicy, readiness.GetProperty("policy").GetString());
    }

    [Fact]
    public async Task ProjectReadinessPolicy_DefaultsToWarn_UpdatesViaPut_AndSurfacesAcrossProjectEndpoints()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);

        using (var invalid = await host.Client.PostAsJsonAsync("/api/projects", new { name = "Bad Policy", readinessPolicy = "Bogus" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        }

        using var createdResp = await host.Client.PostAsJsonAsync("/api/projects", new { name = "Default Warn Project" });
        Assert.Equal(HttpStatusCode.Created, createdResp.StatusCode);
        var created = await ReadJsonAsync(createdResp);
        var projectId = created.GetProperty("id").GetInt32();
        Assert.Equal("Warn", created.GetProperty("readinessPolicy").GetString());

        using var featResp = await host.Client.PostAsJsonAsync($"/api/projects/{projectId}/features", new { name = "F1" });
        Assert.Equal(HttpStatusCode.Created, featResp.StatusCode);
        var featureId = (await ReadJsonAsync(featResp)).GetProperty("id").GetInt32();
        var taskId = await CreateTaskAsync(host.Client, featureId, name: "Board Task");

        using (var putResp = await host.Client.PutAsJsonAsync($"/api/projects/{projectId}", new { readinessPolicy = "Enforce" }))
        {
            Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
            var updated = await ReadJsonAsync(putResp);
            Assert.Equal("Enforce", updated.GetProperty("readinessPolicy").GetString());
        }

        using (var listResp = await host.Client.GetAsync("/api/projects"))
        {
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            var list = await ReadJsonAsync(listResp);
            var item = list.EnumerateArray().Single(p => p.GetProperty("id").GetInt32() == projectId);
            Assert.Equal((int)ReadinessPolicy.Enforce, item.GetProperty("readinessPolicy").GetInt32());
        }

        using (var getResp = await host.Client.GetAsync($"/api/projects/{projectId}"))
        {
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            var proj = await ReadJsonAsync(getResp);
            Assert.Equal("Enforce", proj.GetProperty("readinessPolicy").GetString());
        }

        using (var ctxResp = await host.Client.GetAsync($"/api/projects/{projectId}/context"))
        {
            Assert.Equal(HttpStatusCode.OK, ctxResp.StatusCode);
            var ctx = await ReadJsonAsync(ctxResp);
            Assert.Equal("Enforce", ctx.GetProperty("project").GetProperty("readinessPolicy").GetString());
            var ctxTask = ctx.GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("id").GetInt32() == taskId);
            Assert.False(ctxTask.GetProperty("readiness").GetProperty("isReady").GetBoolean());
        }

        using (var boardResp = await host.Client.GetAsync($"/api/projects/{projectId}/board"))
        {
            Assert.Equal(HttpStatusCode.OK, boardResp.StatusCode);
            var board = await ReadJsonAsync(boardResp);
            Assert.Equal("Enforce", board.GetProperty("project").GetProperty("readinessPolicy").GetString());
            var todoCard = board.GetProperty("Todo").EnumerateArray().Single(t => t.GetProperty("id").GetInt32() == taskId);
            Assert.False(todoCard.GetProperty("readiness").GetProperty("isReady").GetBoolean());
            Assert.Equal(4, todoCard.GetProperty("readiness").GetProperty("unmetCount").GetInt32());
        }
    }

    [Fact]
    public async Task TaskEffort_ImpactPlanClear_AndOptimisticPatchEndpoints_FollowContracts()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (_, featureId) = await CreateProjectAndFeatureAsync(host.Client, "Warn");

        // Omitting storyPoints persists null (= Unestimated, effort check fails).
        var leafId = await CreateTaskAsync(host.Client, featureId, name: "Unestimated Leaf");
        using (var getLeaf = await host.Client.GetAsync($"/api/tasks/{leafId}"))
        {
            var leaf = await ReadJsonAsync(getLeaf);
            Assert.Equal(JsonValueKind.Null, leaf.GetProperty("storyPoints").ValueKind);
            var effortCheck = leaf.GetProperty("readiness").GetProperty("checks").EnumerateArray()
                .Single(c => c.GetProperty("key").GetString() == "effort");
            Assert.False(effortCheck.GetProperty("passed").GetBoolean());
        }

        // StoryPoints < 3 rejected with 422.
        using (var badSp = await host.Client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "Too Small",
            storyPoints = 2
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badSp.StatusCode);
        }

        // Rolled-up parent (own storyPoints = null, child storyPoints = 5) passes effort check.
        var parentId = await CreateTaskAsync(host.Client, featureId, name: "Parent Epic", impact: "Why", plan: "Step 1");
        using (var childResp = await host.Client.PostAsJsonAsync($"/api/tasks/{parentId}/child-tasks", new
        {
            name = "Sized Child",
            storyPoints = 5
        }))
        {
            Assert.Equal(HttpStatusCode.Created, childResp.StatusCode);
        }
        using (var getParent = await host.Client.GetAsync($"/api/tasks/{parentId}"))
        {
            var parent = await ReadJsonAsync(getParent);
            Assert.Equal(JsonValueKind.Null, parent.GetProperty("storyPoints").ValueKind);
            var effortCheck = parent.GetProperty("readiness").GetProperty("checks").EnumerateArray()
                .Single(c => c.GetProperty("key").GetString() == "effort");
            Assert.True(effortCheck.GetProperty("passed").GetBoolean());
        }

        // Optimistic PATCH /impact and /plan (204, 409 stale, 404 missing, 422 > 2000).
        const string initialImpact = "Initial impact";
        const string nextImpact = "Updated impact";
        const string initialPlan = "Step 1: verify AC-1";
        const string nextPlan = "Step 1: update\nStep 2: verify AC-1";

        using (var putSetup = await host.Client.PutAsJsonAsync($"/api/tasks/{leafId}", new
        {
            name = "Unestimated Leaf",
            impact = initialImpact,
            plan = initialPlan
        }))
        {
            Assert.Equal(HttpStatusCode.OK, putSetup.StatusCode);
        }

        using (var staleImpact = await host.Client.PatchAsJsonAsync($"/api/tasks/{leafId}/impact", new
        {
            expectedSha256 = Sha256Hex("wrong"),
            impact = nextImpact,
            actor = "tester"
        }))
        {
            Assert.Equal(HttpStatusCode.Conflict, staleImpact.StatusCode);
        }

        using (var tooLongImpact = await host.Client.PatchAsJsonAsync($"/api/tasks/{leafId}/impact", new
        {
            expectedSha256 = Sha256Hex(initialImpact),
            impact = new string('x', 2001),
            actor = "tester"
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLongImpact.StatusCode);
        }

        using (var missingImpact = await host.Client.PatchAsJsonAsync("/api/tasks/999999/impact", new
        {
            expectedSha256 = Sha256Hex(initialImpact),
            impact = nextImpact
        }))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingImpact.StatusCode);
        }

        using (var okImpact = await host.Client.PatchAsJsonAsync($"/api/tasks/{leafId}/impact", new
        {
            expectedSha256 = Sha256Hex(initialImpact),
            impact = nextImpact,
            actor = "tester"
        }))
        {
            Assert.Equal(HttpStatusCode.NoContent, okImpact.StatusCode);
        }

        using (var stalePlan = await host.Client.PatchAsJsonAsync($"/api/tasks/{leafId}/plan", new
        {
            expectedSha256 = Sha256Hex("wrong-plan"),
            plan = nextPlan,
            actor = "tester"
        }))
        {
            Assert.Equal(HttpStatusCode.Conflict, stalePlan.StatusCode);
        }

        using (var missingPlan = await host.Client.PatchAsJsonAsync("/api/tasks/999999/plan", new
        {
            expectedSha256 = Sha256Hex(initialPlan),
            plan = nextPlan
        }))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingPlan.StatusCode);
        }

        using (var okPlan = await host.Client.PatchAsJsonAsync($"/api/tasks/{leafId}/plan", new
        {
            expectedSha256 = Sha256Hex(initialPlan),
            plan = nextPlan,
            actor = "tester"
        }))
        {
            Assert.Equal(HttpStatusCode.NoContent, okPlan.StatusCode);
        }

        // ClearImpact & ClearPlan on PUT /api/tasks/{id}
        using (var clearedResp = await host.Client.PutAsJsonAsync($"/api/tasks/{leafId}", new
        {
            name = "Unestimated Leaf",
            clearImpact = true,
            clearPlan = true
        }))
        {
            Assert.Equal(HttpStatusCode.OK, clearedResp.StatusCode);
            var cleared = await ReadJsonAsync(clearedResp);
            Assert.Equal(JsonValueKind.Null, cleared.GetProperty("impact").ValueKind);
            Assert.Equal(JsonValueKind.Null, cleared.GetProperty("plan").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, cleared.GetProperty("planUpdatedAt").ValueKind);
        }
    }

    [Fact]
    public async Task PlanApproval_ValidatesNonEmptyPlan_AndInvalidatesOnNonToggleEditsOnly()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (_, featureId) = await CreateProjectAndFeatureAsync(host.Client, "EnforceWithApproval");
        var taskId = await CreateTaskAsync(host.Client, featureId, name: "Approvable Task", impact: "High value", storyPoints: 5);

        // Missing task -> 404; empty plan -> 422
        using (var missing = await host.Client.PostAsJsonAsync("/api/tasks/999999/plan/approve", new { actor = "Joel" }))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        using (var emptyPlan = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/plan/approve", new { actor = "Joel" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, emptyPlan.StatusCode);
        }

        // Add Plan + 2 ACs, then approve
        using var putPlan = await host.Client.PutAsJsonAsync($"/api/tasks/{taskId}", new
        {
            name = "Approvable Task",
            plan = "1. Implement\n2. Verify AC-1 and AC-2"
        });
        Assert.Equal(HttpStatusCode.OK, putPlan.StatusCode);

        var ac1Resp = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new
        {
            text = "Endpoint returns 200",
            planReference = "Step 2"
        });
        Assert.Equal(HttpStatusCode.Created, ac1Resp.StatusCode);
        var ac1Id = (await ReadJsonAsync(ac1Resp)).GetProperty("id").GetInt32();

        var ac2Resp = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new
        {
            text = "Metrics recorded"
        });
        Assert.Equal(HttpStatusCode.Created, ac2Resp.StatusCode);
        var ac2Id = (await ReadJsonAsync(ac2Resp)).GetProperty("id").GetInt32();

        async Task AssertApprovedAsync()
        {
            using var resp = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/plan/approve", new { actor = "Reviewer" });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = await ReadJsonAsync(resp);
            Assert.Equal("Reviewer", body.GetProperty("planApprovedBy").GetString());
            Assert.NotEqual(JsonValueKind.Null, body.GetProperty("planApprovedAt").ValueKind);
            Assert.True(body.GetProperty("readiness").GetProperty("isApproved").GetBoolean());
        }

        async Task AssertApprovalClearedAsync()
        {
            using var resp = await host.Client.GetAsync($"/api/tasks/{taskId}");
            var task = await ReadJsonAsync(resp);
            Assert.Equal(JsonValueKind.Null, task.GetProperty("planApprovedBy").ValueKind);
            Assert.Equal(JsonValueKind.Null, task.GetProperty("planApprovedAt").ValueKind);
            Assert.False(task.GetProperty("readiness").GetProperty("isApproved").GetBoolean());
        }

        await AssertApprovedAsync();

        // Toggling AC Completed MUST NOT invalidate PlanApprovedAt
        using (var toggleResp = await host.Client.PutAsJsonAsync($"/api/acceptance-criteria/{ac1Id}", new { completed = true }))
        {
            Assert.Equal(HttpStatusCode.OK, toggleResp.StatusCode);
        }
        using (var afterToggle = await host.Client.GetAsync($"/api/tasks/{taskId}"))
        {
            var t = await ReadJsonAsync(afterToggle);
            Assert.Equal("Reviewer", t.GetProperty("planApprovedBy").GetString());
            Assert.True(t.GetProperty("readiness").GetProperty("isApproved").GetBoolean());
        }

        // Changing Impact invalidates
        using (var editImpact = await host.Client.PutAsJsonAsync($"/api/tasks/{taskId}", new { name = "Approvable Task", impact = "Expanded blast radius" }))
        {
            Assert.Equal(HttpStatusCode.OK, editImpact.StatusCode);
        }
        await AssertApprovalClearedAsync();

        // Changing StoryPoints invalidates
        await AssertApprovedAsync();
        using (var editSp = await host.Client.PutAsJsonAsync($"/api/tasks/{taskId}", new { name = "Approvable Task", storyPoints = 8 }))
        {
            Assert.Equal(HttpStatusCode.OK, editSp.StatusCode);
        }
        await AssertApprovalClearedAsync();

        // Changing Plan via PATCH invalidates
        await AssertApprovedAsync();
        using (var patchPlan = await host.Client.PatchAsJsonAsync($"/api/tasks/{taskId}/plan", new
        {
            expectedSha256 = Sha256Hex("1. Implement\n2. Verify AC-1 and AC-2"),
            plan = "1. Implement v2\n2. Verify AC-1 and AC-2"
        }))
        {
            Assert.Equal(HttpStatusCode.NoContent, patchPlan.StatusCode);
        }
        await AssertApprovalClearedAsync();

        // Changing AC Text invalidates
        await AssertApprovedAsync();
        using (var editAcText = await host.Client.PutAsJsonAsync($"/api/acceptance-criteria/{ac1Id}", new { text = "Endpoint returns 200 OK" }))
        {
            Assert.Equal(HttpStatusCode.OK, editAcText.StatusCode);
        }
        await AssertApprovalClearedAsync();

        // Changing AC SortOrder invalidates
        await AssertApprovedAsync();
        using (var editAcOrder = await host.Client.PutAsJsonAsync($"/api/acceptance-criteria/{ac1Id}", new { sortOrder = 10 }))
        {
            Assert.Equal(HttpStatusCode.OK, editAcOrder.StatusCode);
        }
        await AssertApprovalClearedAsync();

        // Changing AC PlanReference invalidates
        await AssertApprovedAsync();
        using (var editAcRef = await host.Client.PutAsJsonAsync($"/api/acceptance-criteria/{ac2Id}", new { planReference = "Step 2" }))
        {
            Assert.Equal(HttpStatusCode.OK, editAcRef.StatusCode);
        }
        await AssertApprovalClearedAsync();

        // Adding / Deleting AC (membership) invalidates
        await AssertApprovedAsync();
        using (var addAc3 = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new { text = "Third check" }))
        {
            Assert.Equal(HttpStatusCode.Created, addAc3.StatusCode);
            var ac3Id = (await ReadJsonAsync(addAc3)).GetProperty("id").GetInt32();
            await AssertApprovalClearedAsync();

            await AssertApprovedAsync();
            using var delAc3 = await host.Client.DeleteAsync($"/api/acceptance-criteria/{ac3Id}");
            Assert.Equal(HttpStatusCode.NoContent, delAc3.StatusCode);
            await AssertApprovalClearedAsync();
        }
    }

    [Fact]
    public async Task DefinitionOfReady_RefusesAllEntryPointsWith422AndZeroResidue_AndOverrideAuditsCleanly()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (projectId, featureId) = await CreateProjectAndFeatureAsync(host.Client, "Enforce", "DoR Gate Board");

        // 1. POST /api/features/{id}/tasks -> InProgress refused with 422
        using (var postTaskRefused = await host.Client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "Unready Create",
            status = "InProgress"
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, postTaskRefused.StatusCode);
            var body = await ReadJsonAsync(postTaskRefused);
            AssertDefinitionOfReady422Payload(body, 0, "Enforce", "impact", "plan", "effort", "acceptance_criteria");
        }
        await using (var dbCheck = await factory.CreateDbContextAsync())
        {
            Assert.Empty(await dbCheck.Tasks.ToListAsync());
        }

        // Seed parent task (Todo, has Impact + Plan so child can inherit them, but child lacks StoryPoints + AC)
        var parentId = await CreateTaskAsync(
            host.Client, featureId, "Parent Task", "Todo",
            impact: "Parent impact", plan: "Parent plan", storyPoints: 5);

        // 2. POST /api/tasks/{id}/child-tasks -> InProgress refused with 422
        using (var postChildRefused = await host.Client.PostAsJsonAsync($"/api/tasks/{parentId}/child-tasks", new
        {
            name = "Unready Child",
            status = "InProgress"
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, postChildRefused.StatusCode);
            var body = await ReadJsonAsync(postChildRefused);
            AssertDefinitionOfReady422Payload(body, 0, "Enforce", "effort", "acceptance_criteria");
        }

        // Seed unready Todo task for PUT / PATCH status / PATCH assignee / Workflow command tests
        var taskId = await CreateTaskAsync(host.Client, featureId, "Blocked Todo", "Todo");

        // 3. PUT /api/tasks/{id} -> InProgress refused with 422 and zero side-effect residue
        using (var putRefused = await host.Client.PutAsJsonAsync($"/api/tasks/{taskId}", new
        {
            name = "Blocked Todo Renamed",
            status = "InProgress"
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, putRefused.StatusCode);
            var body = await ReadJsonAsync(putRefused);
            AssertDefinitionOfReady422Payload(body, taskId, "Enforce", "impact", "plan", "effort", "acceptance_criteria");
        }
        await using (var dbCheck = await factory.CreateDbContextAsync())
        {
            var t = await dbCheck.Tasks.SingleAsync(x => x.Id == taskId);
            Assert.Equal("Blocked Todo", t.Name);
            Assert.Equal(WorkStatus.Todo, t.Status);
        }
        await AssertNoStartSideEffectsAsync(factory, taskId);

        // 4. PATCH /api/tasks/{id}/status -> InProgress refused with 422 (and whitespace-only overrideReason still refuses!)
        using (var patchStatusRefused = await host.Client.PatchAsJsonAsync($"/api/tasks/{taskId}/status", new
        {
            status = "InProgress",
            overrideReason = "   \t  "
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, patchStatusRefused.StatusCode);
            var body = await ReadJsonAsync(patchStatusRefused);
            AssertDefinitionOfReady422Payload(body, taskId, "Enforce", "impact", "plan", "effort", "acceptance_criteria");
        }
        await AssertNoStartSideEffectsAsync(factory, taskId);

        // 5. PATCH /api/tasks/{id}/assignee (startWork: true) -> refused with 422 and zero assignee/claim/status residue
        using (var assignRefused = await host.Client.PatchAsJsonAsync($"/api/tasks/{taskId}/assignee", new
        {
            assignee = "agent-1",
            claim = true,
            startWork = true,
            overrideReason = "  "
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, assignRefused.StatusCode);
            var body = await ReadJsonAsync(assignRefused);
            AssertDefinitionOfReady422Payload(body, taskId, "Enforce", "impact", "plan", "effort", "acceptance_criteria");
        }
        await using (var dbCheck = await factory.CreateDbContextAsync())
        {
            var t = await dbCheck.Tasks.SingleAsync(x => x.Id == taskId);
            Assert.Null(t.Assignee);
            Assert.Null(t.ClaimedBy);
            Assert.Equal(WorkStatus.Todo, t.Status);
        }
        await AssertNoStartSideEffectsAsync(factory, taskId);

        // 6. POST /api/workflows/commands (set_task_state -> InProgress) -> refused with 422
        var wfService = new WorkspaceService(factory, TimeProvider.System);
        var captured = await wfService.CaptureAsync(new CaptureRequest("Req", "Body", projectId), "tester", Guid.NewGuid().ToString("N"));
        var briefed = await wfService.SaveBriefAsync(captured.RequestId, captured.Version, new BriefDraft("Outcome", "Scope", "Local", "Verify"), "tester", Guid.NewGuid().ToString("N"));
        var savedPlan = await wfService.SavePlanAsync(
            captured.RequestId,
            briefed.Version,
            [new TaskDraft(Guid.NewGuid(), "WF Task", "Desc", "AC 1", null, "", TaskPriority.Medium, "tester", [])],
            "tester",
            Guid.NewGuid().ToString("N"));
        var wfReq = await wfService.GetAsync(captured.RequestId);
        await wfService.PublishPlanAsync(captured.RequestId, savedPlan.Version, wfReq!.Plans.Single().Id, "tester", Guid.NewGuid().ToString("N"));
        var wfCtx = await wfService.ContextAsync(captured.RequestId);
        var wfItem = wfCtx!.Tasks.Single();
        var wfTaskId = wfItem.TaskId;

        using (var wfRefused = await host.Client.PostAsJsonAsync("/api/workflows/commands", new
        {
            operation = "set_task_state",
            requestId = captured.RequestId,
            expectedVersion = wfCtx.Version,
            actor = "tester",
            key = Guid.NewGuid().ToString("N"),
            itemId = wfItem.Id,
            status = (int)WorkStatus.InProgress
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wfRefused.StatusCode);
            var wfProblem = await ReadJsonAsync(wfRefused);
            Assert.Contains("readiness", wfProblem.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
            // The workflow's ProblemDetails carries the same structured refusal fields as the task API.
            Assert.Equal(wfTaskId, wfProblem.GetProperty("taskId").GetInt32());
            Assert.Equal("Enforce", wfProblem.GetProperty("policy").GetString());
            var wfMissing = wfProblem.GetProperty("missing").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(wfMissing.Count, wfProblem.GetProperty("unmetCount").GetInt32());
            Assert.Contains("impact", wfMissing);
            Assert.Equal("Enforce", wfProblem.GetProperty("readiness").GetProperty("policy").GetString());
        }
        await AssertNoStartSideEffectsAsync(factory, wfTaskId);

        // OverrideReason bypasses cleanly and writes CommentType.Verification + TaskStartOverridden activity event
        using (var overrideResp = await host.Client.PatchAsJsonAsync($"/api/tasks/{taskId}/status", new
        {
            status = "InProgress",
            actor = "lead-eng",
            overrideReason = "Emergency hotfix approved by on-call"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, overrideResp.StatusCode);
            var okBody = await ReadJsonAsync(overrideResp);
            Assert.Equal("InProgress", okBody.GetProperty("status").GetString());
        }

        await using (var dbCheck = await factory.CreateDbContextAsync())
        {
            var verificationComment = await dbCheck.TaskComments.SingleAsync(
                c => c.TaskItemId == taskId && c.Type == CommentType.Verification);
            Assert.Contains("[Readiness Override]", verificationComment.Text);
            Assert.Contains("Emergency hotfix approved by on-call", verificationComment.Text);

            var overrideEvent = await dbCheck.ActivityEvents.SingleAsync(
                e => e.EntityId == taskId && e.EventType == "TaskStartOverridden");
            Assert.Equal("Task", overrideEvent.EntityType);
            Assert.Equal("lead-eng", overrideEvent.Actor);
        }
    }

    [Fact]
    public async Task AcceptanceCriteriaEndpoints_ReturnCodesPlanReferences_PreserveNoOp_AndValidateText()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (_, featureId) = await CreateProjectAndFeatureAsync(host.Client, "Warn");
        var taskId = await CreateTaskAsync(host.Client, featureId, "AC Task");

        using (var blankPost = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new { text = "   " }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blankPost.StatusCode);
            var body = await ReadJsonAsync(blankPost);
            Assert.Equal("Text cannot be empty.", body.GetProperty("message").GetString());
        }

        using var ac1Resp = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new
        {
            text = "First criterion",
            sortOrder = 2,
            planReference = "  Step 2  "
        });
        Assert.Equal(HttpStatusCode.Created, ac1Resp.StatusCode);
        var ac1 = await ReadJsonAsync(ac1Resp);
        var ac1Id = ac1.GetProperty("id").GetInt32();
        Assert.Equal("AC-1", ac1.GetProperty("code").GetString());
        Assert.Equal("Step 2", ac1.GetProperty("planReference").GetString());

        using var ac2Resp = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new
        {
            text = "Second criterion (sorts before first)",
            sortOrder = 1
        });
        Assert.Equal(HttpStatusCode.Created, ac2Resp.StatusCode);
        var ac2 = await ReadJsonAsync(ac2Resp);
        var ac2Id = ac2.GetProperty("id").GetInt32();
        Assert.Equal("AC-1", ac2.GetProperty("code").GetString());

        // GET list confirms renumbered codes
        using (var listResp = await host.Client.GetAsync($"/api/tasks/{taskId}/acceptance-criteria"))
        {
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            var list = await ReadJsonAsync(listResp);
            var items = list.EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            Assert.Equal(ac2Id, items[0].GetProperty("id").GetInt32());
            Assert.Equal("AC-1", items[0].GetProperty("code").GetString());
            Assert.Equal(ac1Id, items[1].GetProperty("id").GetInt32());
            Assert.Equal("AC-2", items[1].GetProperty("code").GetString());
        }

        // Empty {} PUT is a strict no-op (does not bump UpdatedAt or emit ActivityEvent)
        var updatedBefore = ac1.GetProperty("updatedAt").GetDateTime();
        using (var emptyPut = await host.Client.PutAsJsonAsync($"/api/acceptance-criteria/{ac1Id}", new { }))
        {
            Assert.Equal(HttpStatusCode.OK, emptyPut.StatusCode);
            var afterNoOp = await ReadJsonAsync(emptyPut);
            Assert.Equal(updatedBefore, afterNoOp.GetProperty("updatedAt").GetDateTime());
        }

        // Blank text "" on PUT -> 422 "Text cannot be empty."
        using (var blankPut = await host.Client.PutAsJsonAsync($"/api/acceptance-criteria/{ac1Id}", new { text = "" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blankPut.StatusCode);
            var body = await ReadJsonAsync(blankPut);
            Assert.Equal("Text cannot be empty.", body.GetProperty("message").GetString());
        }

        // clearPlanReference clears planReference
        using (var clearRefPut = await host.Client.PutAsJsonAsync($"/api/acceptance-criteria/{ac1Id}", new { clearPlanReference = true }))
        {
            Assert.Equal(HttpStatusCode.OK, clearRefPut.StatusCode);
            var cleared = await ReadJsonAsync(clearRefPut);
            Assert.Equal(JsonValueKind.Null, cleared.GetProperty("planReference").ValueKind);
        }

        // Missing AC -> 404 on PUT and DELETE
        using (var missingPut = await host.Client.PutAsJsonAsync("/api/acceptance-criteria/999999", new { completed = true }))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingPut.StatusCode);
        }
        using (var missingDelete = await host.Client.DeleteAsync("/api/acceptance-criteria/999999"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingDelete.StatusCode);
        }
        using (var okDelete = await host.Client.DeleteAsync($"/api/acceptance-criteria/{ac2Id}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, okDelete.StatusCode);
        }
    }

    [Fact]
    public async Task TaskGetAndContext_ReportPlanDriftDiagnostics()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (_, featureId) = await CreateProjectAndFeatureAsync(host.Client, "Warn");
        var taskId = await CreateTaskAsync(host.Client, featureId, "Drift Task", impact: "Why", plan: "Step 1 AC-1", storyPoints: 5);

        using var acResp = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new
        {
            text = "Initial check",
            completed = true
        });
        Assert.Equal(HttpStatusCode.Created, acResp.StatusCode);
        var acId = (await ReadJsonAsync(acResp)).GetProperty("id").GetInt32();

        // Add Verification comment predating later Plan edit
        using (var commentResp = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/comments", new
        {
            text = "Verified Step 1",
            type = "Verification",
            author = "qa"
        }))
        {
            Assert.Equal(HttpStatusCode.Created, commentResp.StatusCode);
        }

        // Edit Plan after AC completion & Verification comment, and include an out-of-range AC-99 ref
        await Task.Delay(25);
        using (var patchPlan = await host.Client.PatchAsJsonAsync($"/api/tasks/{taskId}/plan", new
        {
            expectedSha256 = Sha256Hex("Step 1 AC-1"),
            plan = "Revised plan referencing AC-1 and unknown AC-99"
        }))
        {
            Assert.Equal(HttpStatusCode.NoContent, patchPlan.StatusCode);
        }

        foreach (var route in new[] { $"/api/tasks/{taskId}", $"/api/tasks/{taskId}/context" })
        {
            using var resp = await host.Client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = await ReadJsonAsync(resp);
            var drift = json.GetProperty("readiness").GetProperty("planDrift");
            Assert.True(drift.GetProperty("isStale").GetBoolean());
            Assert.True(drift.GetProperty("verificationBeforePlanUpdate").GetBoolean());
            var staleIds = drift.GetProperty("staleCompletedCriterionIds").EnumerateArray().Select(e => e.GetInt32()).ToList();
            Assert.Equal([acId], staleIds);
            var invalidRefs = drift.GetProperty("invalidCriterionRefs").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Equal(["AC-99"], invalidRefs);
        }
    }

    [Fact]
    public async Task TaskQuery_ProjectTasks_NextTasks_AndActiveWork_SupportReadinessFiltersAndSummaryCounts()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (projectId, featureId) = await CreateProjectAndFeatureAsync(host.Client, "EnforceWithApproval");

        // Task 1: Ready & Approved (Todo)
        var readyApprovedId = await CreateTaskAsync(
            host.Client, featureId, "Ready Approved", "Todo",
            impact: "High", plan: "1. Build\n2. Verify AC-1", storyPoints: 5);
        await host.Client.PostAsJsonAsync($"/api/tasks/{readyApprovedId}/acceptance-criteria", new { text = "Works" });
        using (var appResp = await host.Client.PostAsJsonAsync($"/api/tasks/{readyApprovedId}/plan/approve", new { actor = "Lead" }))
        {
            Assert.Equal(HttpStatusCode.OK, appResp.StatusCode);
        }
        await host.Client.PatchAsJsonAsync($"/api/tasks/{readyApprovedId}/assignee", new { assignee = "alice", claim = true });

        // Task 2: Estimated & Unapproved (Todo)
        var unapprovedId = await CreateTaskAsync(
            host.Client, featureId, "Estimated Unapproved", "Todo",
            impact: "Med", plan: "1. Do", storyPoints: 3);
        await host.Client.PostAsJsonAsync($"/api/tasks/{unapprovedId}/acceptance-criteria", new { text = "Tested" });

        // Task 3: Unestimated & Unready (Backlog)
        var unestimatedId = await CreateTaskAsync(host.Client, featureId, "Unestimated", "Backlog");

        // GET /api/tasks summary counts + filters
        using (var allResp = await host.Client.GetAsync($"/api/tasks?projectId={projectId}"))
        {
            Assert.Equal(HttpStatusCode.OK, allResp.StatusCode);
            var body = await ReadJsonAsync(allResp);
            Assert.Equal(3, body.GetProperty("total").GetInt32());
            Assert.Equal(2, body.GetProperty("summary").GetProperty("unreadyCount").GetInt32());
            Assert.Equal(1, body.GetProperty("summary").GetProperty("unestimatedCount").GetInt32());
        }

        using (var readyOnly = await host.Client.GetAsync($"/api/tasks?projectId={projectId}&ready=true&planApproved=true"))
        {
            var body = await ReadJsonAsync(readyOnly);
            var ids = body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt32()).ToList();
            Assert.Equal([readyApprovedId], ids);
        }

        using (var unestOnly = await host.Client.GetAsync($"/api/tasks?projectId={projectId}&estimated=false"))
        {
            var body = await ReadJsonAsync(unestOnly);
            var ids = body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt32()).ToList();
            Assert.Equal([unestimatedId], ids);
        }

        // GET /api/projects/{projectId}/tasks filters
        using (var projTasks = await host.Client.GetAsync($"/api/projects/{projectId}/tasks?ready=false&estimated=true"))
        {
            Assert.Equal(HttpStatusCode.OK, projTasks.StatusCode);
            var items = await ReadJsonAsync(projTasks);
            var ids = items.EnumerateArray().Select(i => i.GetProperty("id").GetInt32()).ToList();
            Assert.Equal([unapprovedId], ids);
        }

        // GET /api/projects/{id}/next-tasks filters
        using (var nextReady = await host.Client.GetAsync($"/api/projects/{projectId}/next-tasks?ready=true&planApproved=true"))
        {
            Assert.Equal(HttpStatusCode.OK, nextReady.StatusCode);
            var body = await ReadJsonAsync(nextReady);
            var recs = body.GetProperty("recommendations").EnumerateArray().Select(r => r.GetProperty("id").GetInt32()).ToList();
            Assert.Equal([readyApprovedId], recs);
        }

        // GET /api/tasks/active-work & /api/projects/{projectId}/active-work expose storyPoints & readiness
        foreach (var route in new[] { "/api/tasks/active-work", $"/api/projects/{projectId}/active-work" })
        {
            using var awResp = await host.Client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, awResp.StatusCode);
            var aw = await ReadJsonAsync(awResp);
            var alice = aw.GetProperty("workers").EnumerateArray().Single(w => w.GetProperty("worker").GetString() == "alice");
            var activeTask = alice.GetProperty("activeTasks").EnumerateArray().Single();
            Assert.Equal(readyApprovedId, activeTask.GetProperty("id").GetInt32());
            Assert.Equal(5, activeTask.GetProperty("storyPoints").GetInt32());
            Assert.True(activeTask.GetProperty("readiness").GetProperty("isReady").GetBoolean());
        }
    }

    [Fact]
    public async Task ExportPlanEndpoint_RespectsImpactPlansAndReadinessSummaryQueryParams()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (projectId, featureId) = await CreateProjectAndFeatureAsync(host.Client, "Enforce", "Export Readiness Board");

        var taskId = await CreateTaskAsync(
            host.Client, featureId, "Exported Task", "Todo",
            impact: "UniqueImpactMarker-941", plan: "UniquePlanMarker-942", storyPoints: 5);
        await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new { text = "Criteria checked" });

        // Excluded when flags are false
        using (var excludedResp = await host.Client.GetAsync(
            $"/api/projects/{projectId}/export-plan?format=html&detail=full&impact=false&plans=false&readinessSummary=false"))
        {
            Assert.Equal(HttpStatusCode.OK, excludedResp.StatusCode);
            var html = await excludedResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("UniqueImpactMarker-941", html);
            Assert.DoesNotContain("UniquePlanMarker-942", html);
            Assert.DoesNotContain("report-readiness-summary", html);
        }

        // Included when flags are true
        using (var includedResp = await host.Client.GetAsync(
            $"/api/projects/{projectId}/export-plan?format=html&detail=full&impact=true&plans=true&readinessSummary=true"))
        {
            Assert.Equal(HttpStatusCode.OK, includedResp.StatusCode);
            var html = await includedResp.Content.ReadAsStringAsync();
            Assert.Contains("UniqueImpactMarker-941", html);
            Assert.Contains("UniquePlanMarker-942", html);
            Assert.Contains("report-readiness-summary", html);
        }
    }

    [Fact]
    public async Task NativeMcpHttpEndpoint_ExposesApprovePlanAndReadinessEnforcement()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);

        var (projErr, _, projJson) = await host.CallMcpToolAsync("create_project", new
        {
            name = "MCP Readiness Project",
            readinessPolicy = "EnforceWithApproval"
        });
        Assert.False(projErr);
        var projectId = projJson!.Value.GetProperty("id").GetInt32();

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Features.Add(new Feature { ProjectId = projectId, Name = "MCP Feature" });
            await db.SaveChangesAsync();
        }
        int featureId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            featureId = (await db.Features.SingleAsync(f => f.ProjectId == projectId)).Id;
        }

        var (createErr, _, taskJson) = await host.CallMcpToolAsync("create_task", new
        {
            featureId,
            name = "MCP Readiness Task",
            impact = "Prevent unready start",
            plan = "Step 1: Verify AC-1",
            storyPoints = 5
        });
        Assert.False(createErr);
        var taskId = taskJson!.Value.GetProperty("id").GetInt32();

        await host.CallMcpToolAsync("create_acceptance_criterion", new
        {
            taskId,
            text = "MCP criterion passes",
            planReference = "Step 1"
        });

        // Unapproved start refused over /mcp
        var (startErr, startErrText, _) = await host.CallMcpToolAsync("update_task_status", new
        {
            taskId,
            status = "InProgress"
        });
        Assert.True(startErr);
        Assert.Contains("approve_task_plan", startErrText);

        // Approve via approve_task_plan over /mcp
        var (approveErr, _, approveJson) = await host.CallMcpToolAsync("approve_task_plan", new
        {
            taskId,
            actor = "mcp-reviewer"
        });
        Assert.False(approveErr);
        Assert.Equal("mcp-reviewer", approveJson!.Value.GetProperty("planApprovedBy").GetString());
        Assert.True(approveJson.Value.GetProperty("readiness").GetProperty("isReady").GetBoolean());

        // Start succeeds after approval
        var (startOkErr, _, startOkJson) = await host.CallMcpToolAsync("update_task_status", new
        {
            taskId,
            status = "InProgress"
        });
        Assert.False(startOkErr);
        Assert.Equal("InProgress", startOkJson!.Value.GetProperty("status").GetString());
    }

    // Spec rules from docs/TASK-READINESS.md that the tests above do not assert.

    [Fact]
    public async Task PatchPlan_WithMalformedExpectedSha256_Returns422_AndLeavesThePlanUntouched()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (_, featureId) = await CreateProjectAndFeatureAsync(host.Client, "Warn");
        const string plan = "1. Add the endpoint (AC-1)";
        var taskId = await CreateTaskAsync(host.Client, featureId, "Hash Task", plan: plan);
        var currentHash = Sha256Hex(plan);

        DateTime planUpdatedAtBefore;
        using (var getBefore = await host.Client.GetAsync($"/api/tasks/{taskId}"))
            planUpdatedAtBefore = (await ReadJsonAsync(getBefore)).GetProperty("planUpdatedAt").GetDateTime();

        string[] malformedHashes =
        [
            "not-a-sha256",
            currentHash[..63],     // one hex digit short
            currentHash + "0",     // one hex digit too many
            new string('g', 64),   // right length, not hexadecimal
            ""
        ];
        foreach (var expectedSha256 in malformedHashes)
        {
            using var resp = await host.Client.PatchAsJsonAsync($"/api/tasks/{taskId}/plan", new
            {
                expectedSha256,
                plan = "Overwritten plan",
                actor = "tester"
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
            Assert.Contains("ExpectedSha256", (await ReadJsonAsync(resp)).GetProperty("message").GetString());
        }

        using (var getAfter = await host.Client.GetAsync($"/api/tasks/{taskId}"))
        {
            var task = await ReadJsonAsync(getAfter);
            Assert.Equal(plan, task.GetProperty("plan").GetString());
            Assert.Equal(planUpdatedAtBefore, task.GetProperty("planUpdatedAt").GetDateTime());
        }

        // The same body with the well-formed current hash succeeds, so the 422s came from the hash alone.
        using var accepted = await host.Client.PatchAsJsonAsync($"/api/tasks/{taskId}/plan", new
        {
            expectedSha256 = currentHash,
            plan = "Overwritten plan",
            actor = "tester"
        });
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
    }

    [Fact]
    public async Task TaskContext_ReturnsImpactPlanAndApprovalFields_AndCriteriaNumberedBySortOrderWithPlanReferences()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (_, featureId) = await CreateProjectAndFeatureAsync(host.Client, "EnforceWithApproval");
        const string impact = "Support staff stop re-keying orders; rollback is one config flag.";
        const string plan = "1. Add the importer (AC-1)\n2. Backfill (AC-2)\n3. Verify totals (AC-3)";
        var taskId = await CreateTaskAsync(host.Client, featureId, "Context Task", impact: impact, plan: plan, storyPoints: 5);

        async Task<int> AddCriterionAsync(string text, int sortOrder, string? planReference)
        {
            using var resp = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/acceptance-criteria", new { text, sortOrder, planReference });
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
            return (await ReadJsonAsync(resp)).GetProperty("id").GetInt32();
        }

        // Added out of order: the AC-N codes must follow (SortOrder, Id), not insertion order.
        var totalsId = await AddCriterionAsync("Totals match the ledger", sortOrder: 2, planReference: "Step 3");
        var importerId = await AddCriterionAsync("Importer reads the CSV", sortOrder: 0, planReference: "Step 1");
        var backfillId = await AddCriterionAsync("Backfill is idempotent", sortOrder: 1, planReference: null);

        using (var approve = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/plan/approve", new { actor = "Plan Reviewer" }))
            Assert.Equal(HttpStatusCode.OK, approve.StatusCode);

        TaskItem stored;
        await using (var db = await factory.CreateDbContextAsync())
            stored = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        Assert.NotNull(stored.PlanUpdatedAt);
        Assert.NotNull(stored.PlanApprovedAt);

        using var contextResp = await host.Client.GetAsync($"/api/tasks/{taskId}/context");
        Assert.Equal(HttpStatusCode.OK, contextResp.StatusCode);
        var context = await ReadJsonAsync(contextResp);

        var task = context.GetProperty("task");
        Assert.Equal(impact, task.GetProperty("impact").GetString());
        Assert.Equal(plan, task.GetProperty("plan").GetString());
        Assert.Equal(stored.PlanUpdatedAt, task.GetProperty("planUpdatedAt").GetDateTime());
        Assert.Equal("Plan Reviewer", task.GetProperty("planApprovedBy").GetString());
        Assert.Equal(stored.PlanApprovedAt, task.GetProperty("planApprovedAt").GetDateTime());
        Assert.True(context.GetProperty("readiness").GetProperty("isApproved").GetBoolean());

        var criteria = context.GetProperty("acceptanceCriteria").EnumerateArray().ToList();
        Assert.Equal(["AC-1", "AC-2", "AC-3"], criteria.Select(c => c.GetProperty("code").GetString()).ToList());
        Assert.Equal([importerId, backfillId, totalsId], criteria.Select(c => c.GetProperty("id").GetInt32()).ToList());
        Assert.Equal(["Step 1", null, "Step 3"], criteria.Select(c => c.GetProperty("planReference").GetString()).ToList());
    }

    [Fact]
    public async Task NextTasks_EstimatedFilter_SplitsCandidatesByStoryPoints_AndEachCandidateCarriesStoryPointsAndReadiness()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);
        var (projectId, featureId) = await CreateProjectAndFeatureAsync(host.Client, "Enforce");

        var readyId = await CreateTaskAsync(host.Client, featureId, "Sized and ready", impact: "Why", plan: "1. Do it (AC-1)", storyPoints: 5);
        var sizedUnreadyId = await CreateTaskAsync(host.Client, featureId, "Sized but unready", storyPoints: 3);
        var unsizedId = await CreateTaskAsync(host.Client, featureId, "Unsized", impact: "Why", plan: "1. Do it (AC-1)");
        foreach (var id in new[] { readyId, unsizedId })
        {
            using var ac = await host.Client.PostAsJsonAsync($"/api/tasks/{id}/acceptance-criteria", new { text = "Works end to end" });
            Assert.Equal(HttpStatusCode.Created, ac.StatusCode);
        }

        async Task<Dictionary<int, JsonElement>> NextTasksAsync(string query)
        {
            using var resp = await host.Client.GetAsync($"/api/projects/{projectId}/next-tasks{query}");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return (await ReadJsonAsync(resp)).GetProperty("recommendations").EnumerateArray()
                .ToDictionary(r => r.GetProperty("id").GetInt32());
        }

        static List<string> Missing(JsonElement candidate) =>
            candidate.GetProperty("readiness").GetProperty("missing").EnumerateArray().Select(e => e.GetString()!).ToList();

        var estimated = await NextTasksAsync("?estimated=true");
        Assert.Equal(new[] { readyId, sizedUnreadyId }.Order(), estimated.Keys.Order());
        Assert.Equal(5, estimated[readyId].GetProperty("storyPoints").GetInt32());
        Assert.True(estimated[readyId].GetProperty("readiness").GetProperty("isReady").GetBoolean());
        Assert.Empty(Missing(estimated[readyId]));
        Assert.Equal(3, estimated[sizedUnreadyId].GetProperty("storyPoints").GetInt32());
        Assert.False(estimated[sizedUnreadyId].GetProperty("readiness").GetProperty("isReady").GetBoolean());
        Assert.Equal(["impact", "plan", "acceptance_criteria"], Missing(estimated[sizedUnreadyId]));

        var unestimated = await NextTasksAsync("?estimated=false");
        var (onlyId, unsized) = Assert.Single(unestimated);
        Assert.Equal(unsizedId, onlyId);
        Assert.Equal(JsonValueKind.Null, unsized.GetProperty("storyPoints").ValueKind);
        Assert.False(unsized.GetProperty("readiness").GetProperty("isReady").GetBoolean());
        Assert.Equal(["effort"], Missing(unsized));

        // Without the filter all three are candidates, and each still carries both fields.
        var unfiltered = await NextTasksAsync("");
        Assert.Equal(new[] { readyId, sizedUnreadyId, unsizedId }.Order(), unfiltered.Keys.Order());
        Assert.All(unfiltered.Values, candidate =>
        {
            Assert.True(candidate.TryGetProperty("storyPoints", out _));
            Assert.Equal(JsonValueKind.Object, candidate.GetProperty("readiness").ValueKind);
        });
    }

    [Fact]
    public async Task ExportPlan_WithoutReadinessFlags_ShowsSummaryUnlessPolicyIsOff_ImpactByDefault_AndPlansOnlyAtFullDetail()
    {
        using var factory = new SqliteFileTestFactory();
        await using var host = await ReadinessHost.StartAsync(factory);

        async Task<string> ExportAsync(int projectId, string detail)
        {
            // No impact, plans or readinessSummary parameter: only the defaults decide.
            using var resp = await host.Client.GetAsync($"/api/projects/{projectId}/export-plan?format=html&detail={detail}");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return await resp.Content.ReadAsStringAsync();
        }

        // The active policy alone turns the summary on: the project's only task has no readiness metadata yet.
        var (warnProjectId, warnFeatureId) = await CreateProjectAndFeatureAsync(host.Client, "Warn", "Warn Export Board");
        await CreateTaskAsync(host.Client, warnFeatureId, "Plain task");
        Assert.Contains("data-testid=\"report-readiness-summary\"", await ExportAsync(warnProjectId, "executive"));

        // Under Off with no readiness metadata the default leaves the summary out.
        var (offProjectId, offFeatureId) = await CreateProjectAndFeatureAsync(host.Client, "Off", "Off Export Board");
        await CreateTaskAsync(host.Client, offFeatureId, "Plain task");
        Assert.DoesNotContain("report-readiness-summary", await ExportAsync(offProjectId, "executive"));
        Assert.DoesNotContain("report-readiness-summary", await ExportAsync(offProjectId, "full"));

        var taskId = await CreateTaskAsync(
            host.Client, warnFeatureId, "Documented task",
            impact: "DefaultImpactMarker-5301", plan: "DefaultPlanMarker-5302", storyPoints: 5);

        var executive = await ExportAsync(warnProjectId, "executive");
        Assert.Contains("data-testid=\"report-readiness-summary\"", executive);
        Assert.Contains($"data-testid=\"report-task-impact-{taskId}\"", executive);
        Assert.Contains("DefaultImpactMarker-5301", executive);
        Assert.DoesNotContain($"data-testid=\"report-task-plan-{taskId}\"", executive);
        Assert.DoesNotContain("DefaultPlanMarker-5302", executive);

        var full = await ExportAsync(warnProjectId, "full");
        Assert.Contains("data-testid=\"report-readiness-summary\"", full);
        Assert.Contains($"data-testid=\"report-task-impact-{taskId}\"", full);
        Assert.Contains("DefaultImpactMarker-5301", full);
        Assert.Contains($"data-testid=\"report-task-plan-{taskId}\"", full);
        Assert.Contains("DefaultPlanMarker-5302", full);
    }
}
