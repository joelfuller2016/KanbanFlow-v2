using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace KanbanFlow.Tests;

public sealed class TaskAssignmentAndQueryTests
{
    [Fact]
    public async Task ClaimAsync_AutoAssignsUnassignedTask_WhilePreservingPreAssignedOwner()
    {
        using var f = new SqliteTestFactory();
        var (unassignedId, preAssignedId) = SeedTwoTasks(f, secondAssignee: "alice");
        var svc = new TaskService(f);

        var claimedUnassigned = await svc.ClaimAsync(unassignedId, "claude-session-1");
        Assert.Equal("claude-session-1", claimedUnassigned.ClaimedBy);
        Assert.Equal("claude-session-1", claimedUnassigned.Assignee);
        Assert.NotNull(claimedUnassigned.ClaimedAt);

        // Pre-existing assignee is preserved when assignToActor is omitted/null.
        var claimedPreAssigned = await svc.ClaimAsync(preAssignedId, "bob");
        Assert.Equal("bob", claimedPreAssigned.ClaimedBy);
        Assert.Equal("alice", claimedPreAssigned.Assignee);

        // Explicit assignToActor: true overwrites pre-existing assignee.
        var forced = await svc.ClaimAsync(preAssignedId, "bob", assignToActor: true);
        Assert.Equal("bob", forced.Assignee);

        // Explicit assignToActor: false leaves unassigned task unassigned on claim.
        var thirdId = SeedSingleTask(f, assignee: null);
        var optOut = await svc.ClaimAsync(thirdId, "agent-z", assignToActor: false);
        Assert.Equal("agent-z", optOut.ClaimedBy);
        Assert.Null(optOut.Assignee);
    }

    [Fact]
    public async Task ClaimAsync_AuditFailure_RollsBackAutoAssignedAssigneeAndClaim()
    {
        using var f = new SqliteTestFactory();
        var taskId = SeedSingleTask(f, assignee: null);
        var svc = new TaskService(new ThrowOnSaveFactory(f));

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ClaimAsync(taskId, "alice"));

        await using var db = await f.CreateDbContextAsync();
        var persisted = await db.Tasks.AsNoTracking().FirstAsync(t => t.Id == taskId);
        Assert.Null(persisted.ClaimedBy);
        Assert.Null(persisted.ClaimedAt);
        Assert.Null(persisted.Assignee);
    }

    [Fact]
    public async Task AssignAsync_AssignsClaimsAndStartsWorkAtomically_AndRejectsFreshConflict()
    {
        using var f = new SqliteTestFactory();
        var (taskA, taskB) = SeedTwoTasks(f, secondAssignee: null);
        var now = new DateTime(2026, 12, 15, 18, 0, 0, DateTimeKind.Utc);
        var svc = new TaskService(f, TimeSpan.FromHours(1), clock: () => now);

        var assigned = await svc.AssignAsync(taskA, "Joel Fuller", "Joel Fuller", claim: true, startWork: true);
        Assert.Equal("Joel Fuller", assigned.Assignee);
        Assert.Equal("Joel Fuller", assigned.ClaimedBy);
        Assert.Equal(WorkStatus.InProgress, assigned.Status);
        Assert.Null(assigned.CompletedAt);

        // Re-claiming/reassigning by a DIFFERENT worker while claim is fresh conflicts cleanly with zero partial mutation.
        await Assert.ThrowsAsync<TaskClaimConflictException>(
            () => svc.AssignAsync(taskA, "other-worker", "other-worker", claim: true, startWork: true));
        await using (var db = await f.CreateDbContextAsync())
        {
            var intact = await db.Tasks.AsNoTracking().FirstAsync(t => t.Id == taskA);
            Assert.Equal("Joel Fuller", intact.Assignee);
            Assert.Equal("Joel Fuller", intact.ClaimedBy);
            Assert.Equal(WorkStatus.InProgress, intact.Status);
        }

        // Unassigning clears Assignee and logs AssigneeChange comment without disturbing claim unless requested.
        await svc.ClaimAsync(taskB, "worker-b");
        var unassigned = await svc.AssignAsync(taskB, "  ", "Joel Fuller");
        Assert.Null(unassigned.Assignee);
        Assert.Equal("worker-b", unassigned.ClaimedBy);

        await using (var db = await f.CreateDbContextAsync())
        {
            var assigneeComments = await db.TaskComments
                .Where(c => c.TaskItemId == taskA && c.Type == CommentType.AssigneeChange)
                .ToListAsync();
            Assert.Single(assigneeComments);
            Assert.Contains("Joel Fuller", assigneeComments[0].Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TaskQueryService_FiltersAcrossProjectsWorkersStatusesExternalLinksAndSearch()
    {
        using var f = new SqliteTestFactory();
        var now = new DateTime(2026, 12, 15, 19, 0, 0, DateTimeKind.Utc);
        var ttl = new ClaimTtlSetting(TimeSpan.FromHours(2));

        int p1, p2, f1, f2;
        int tActiveId, tStaleId, tUnclaimedInProgId, tDoneId, tBlockedId;

        await using (var db = await f.CreateDbContextAsync())
        {
            var proj1 = new Project { Name = "KanbanFlow" };
            var proj2 = new Project { Name = "Fleet" };
            db.Projects.AddRange(proj1, proj2);
            await db.SaveChangesAsync();
            p1 = proj1.Id;
            p2 = proj2.Id;

            var feat1 = new Feature { Name = "Backend", ProjectId = p1, SortOrder = 1 };
            var feat2 = new Feature { Name = "Collectors", ProjectId = p2, SortOrder = 1 };
            db.Features.AddRange(feat1, feat2);
            await db.SaveChangesAsync();
            f1 = feat1.Id;
            f2 = feat2.Id;

            var tDone = new TaskItem
            {
                FeatureId = f1,
                Name = "Done dependency",
                Status = WorkStatus.Done,
                Priority = TaskPriority.Low,
                Assignee = "Joel Fuller",
                UpdatedAt = now.AddMinutes(-50),
                CompletedAt = now.AddMinutes(-50)
            };
            var tActive = new TaskItem
            {
                FeatureId = f1,
                Name = "Implement query_tasks",
                Description = "Hidden markdown keyword: special-filter-needle",
                Status = WorkStatus.InProgress,
                Priority = TaskPriority.High,
                Assignee = "Joel Fuller",
                ClaimedBy = "claude-lane-1",
                ClaimedAt = now.AddMinutes(-15),
                UpdatedAt = now.AddMinutes(-10)
            };
            var tStale = new TaskItem
            {
                FeatureId = f2,
                Name = "Build board collector",
                Status = WorkStatus.Todo,
                Priority = TaskPriority.Critical,
                Assignee = "FLEET_View",
                ClaimedBy = "stale-agent",
                ClaimedAt = now.AddHours(-10),
                UpdatedAt = now.AddMinutes(-20)
            };
            var tUnclaimedInProg = new TaskItem
            {
                FeatureId = f2,
                Name = "Render sessions tab",
                Status = WorkStatus.InProgress,
                Priority = TaskPriority.Medium,
                Assignee = "FLEET_View",
                UpdatedAt = now.AddMinutes(-5)
            };
            var tBlocked = new TaskItem
            {
                FeatureId = f2,
                Name = "Ship release banner",
                Status = WorkStatus.Todo,
                Priority = TaskPriority.Low,
                UpdatedAt = now.AddMinutes(-30)
            };
            db.Tasks.AddRange(tDone, tActive, tStale, tUnclaimedInProg, tBlocked);
            await db.SaveChangesAsync();

            db.TaskDependencies.Add(new TaskDependency
            {
                ProjectId = p2,
                TaskItemId = tBlocked.Id,
                DependsOnTaskItemId = tActive.Id
            });
            db.ExternalWorkItemLinks.Add(new ExternalWorkItemLink
            {
                TaskId = tStale.Id,
                Provider = ExternalProvider.GitHub,
                RepositoryExternalId = "repo-1",
                RepositoryOwner = "joelfuller2016",
                RepositoryName = "fleet",
                ExternalNumber = 42,
                Url = "https://github.com/joelfuller2016/fleet/issues/42"
            });
            await db.SaveChangesAsync();

            tActiveId = tActive.Id;
            tStaleId = tStale.Id;
            tUnclaimedInProgId = tUnclaimedInProg.Id;
            tDoneId = tDone.Id;
            tBlockedId = tBlocked.Id;
        }

        var svc = new TaskQueryService(f, ttl, () => now);

        // 1. Cross-project worker filter matches Assignee OR fresh ClaimedBy (ignores stale claims by default).
        var byJoel = await svc.QueryTasksAsync(new TaskQueryFilter(Worker: "Joel Fuller", ExcludeDone: true));
        Assert.Equal(tActiveId, Assert.Single(byJoel.Items).Id);
        Assert.Equal("claude-lane-1", byJoel.Items[0].ActiveWorker);

        var byClaude = await svc.QueryTasksAsync(new TaskQueryFilter(ClaimedBy: "claude-lane-1"));
        Assert.Equal(tActiveId, Assert.Single(byClaude.Items).Id);
        Assert.True(byClaude.Items[0].IsClaimActive);
        Assert.False(byClaude.Items[0].IsClaimStale);

        // Stale claimant is excluded unless includeStaleClaims=true.
        Assert.Empty((await svc.QueryTasksAsync(new TaskQueryFilter(ClaimedBy: "stale-agent"))).Items);
        Assert.Equal(tStaleId, Assert.Single((await svc.QueryTasksAsync(new TaskQueryFilter(ClaimedBy: "stale-agent", IncludeStaleClaims: true))).Items).Id);

        // 2. Search matches Description even when IncludeDescription=false, while keeping Item.Description null.
        var needleSearch = await svc.QueryTasksAsync(new TaskQueryFilter(Query: "special-filter-needle", IncludeDescription: false));
        var needleItem = Assert.Single(needleSearch.Items);
        Assert.Equal(tActiveId, needleItem.Id);
        Assert.Null(needleItem.Description);

        // 3. External issue/PR lookup & blocked filter & projectIds scope.
        var extResult = await svc.QueryTasksAsync(new TaskQueryFilter(ExternalNumber: 42, ExternalRepo: "joelfuller2016/fleet"));
        Assert.Equal(tStaleId, Assert.Single(extResult.Items).Id);

        var blockedResult = await svc.QueryTasksAsync(new TaskQueryFilter(IsBlocked: true));
        Assert.Equal(tBlockedId, Assert.Single(blockedResult.Items).Id);
        Assert.Equal([tActiveId], blockedResult.Items[0].DependsOnTaskIds);

        // 4. Limit clamping (0 -> 1) and pagination summary.
        var clamped = await svc.QueryTasksAsync(new TaskQueryFilter(Limit: 0));
        Assert.Equal(1, clamped.Limit);
        Assert.Equal(5, clamped.Total);
        Assert.Equal(1, clamped.Returned);
        Assert.True(clamped.HasMore);
        Assert.Equal(2, clamped.Summary.ByStatus[nameof(WorkStatus.InProgress)]);
        Assert.Equal(1, clamped.Summary.TotalActiveClaims);
        Assert.Equal(1, clamped.Summary.TotalStaleClaims);
        Assert.Equal(1, clamped.Summary.TotalUnassigned);
        Assert.Equal(1, clamped.Summary.TotalBlocked);

        // 5. ActiveWork snapshot groups workers cleanly and surfaces unclaimed InProgress & stale claims.
        var active = await svc.GetActiveWorkAsync(new ActiveWorkFilter());
        Assert.Equal(1, active.Totals.ActiveClaimCount);
        Assert.Equal(1, active.Totals.StaleClaimCount);
        Assert.Equal(2, active.Totals.InProgressCount);
        Assert.Equal(1, active.Totals.UnclaimedInProgressCount);
        Assert.Equal(tUnclaimedInProgId, Assert.Single(active.UnclaimedInProgress).Id);
        Assert.Equal(tStaleId, Assert.Single(active.StaleClaims).Id);

        var fleetWorker = Assert.Single(active.Workers, w => w.Worker == "FLEET_View");
        Assert.Equal(2, fleetWorker.AssignedOpenCount);
        Assert.Equal(1, fleetWorker.InProgressCount);
        Assert.Equal(1, fleetWorker.ByStatus[nameof(WorkStatus.InProgress)]);
        Assert.Equal(1, fleetWorker.ByStatus[nameof(WorkStatus.Todo)]);
        Assert.DoesNotContain(active.Workers, w => w.ActiveTasks.Any(t => t.Id == tDoneId));
    }

    [Fact]
    public async Task RestAndNativeMcpEndpoints_EndToEnd_AssignClaimQueryAndActiveWork()
    {
        using var f = new SqliteFileTestFactory();
        int projectId, featureId, taskId;
        await using (var db = await f.CreateDbContextAsync())
        {
            var project = new Project { Name = "Endpoint & MCP Integration" };
            var feature = new Feature { Name = "API", Project = project };
            var task = new TaskItem { Name = "Wire Fleet query", Feature = feature, Status = WorkStatus.Todo, Priority = TaskPriority.High };
            db.Add(task);
            await db.SaveChangesAsync();
            projectId = project.Id;
            featureId = feature.Id;
            taskId = task.Id;
        }

        await using var app = await StartHostAsync(f);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // 1. REST PATCH /api/tasks/{id}/assignee with claim+startWork
        using (var assignResp = await client.PatchAsJsonAsync($"/api/tasks/{taskId}/assignee", new
        {
            assignee = "Joel Fuller",
            actor = "Joel Fuller",
            claim = true,
            startWork = true
        }))
        {
            Assert.Equal(HttpStatusCode.OK, assignResp.StatusCode);
            var body = await assignResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("InProgress", body.GetProperty("status").GetString());
            Assert.Equal("Joel Fuller", body.GetProperty("assignee").GetString());
            Assert.Equal("Joel Fuller", body.GetProperty("claimedBy").GetString());
            Assert.True(body.GetProperty("isClaimActive").GetBoolean());
            Assert.Equal("Joel Fuller", body.GetProperty("activeWorker").GetString());
        }

        // 2. REST GET /api/tasks & /api/tasks/active-work
        using (var queryResp = await client.GetAsync($"/api/tasks?worker=Joel+Fuller&status=InProgress"))
        {
            Assert.Equal(HttpStatusCode.OK, queryResp.StatusCode);
            var body = await queryResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, body.GetProperty("total").GetInt32());
            Assert.Equal(taskId, body.GetProperty("items")[0].GetProperty("id").GetInt32());
        }

        using (var activeResp = await client.GetAsync($"/api/projects/{projectId}/active-work"))
        {
            Assert.Equal(HttpStatusCode.OK, activeResp.StatusCode);
            var body = await activeResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, body.GetProperty("totals").GetProperty("activeClaimCount").GetInt32());
            Assert.Equal("Joel Fuller", body.GetProperty("workers")[0].GetProperty("worker").GetString());
        }

        // Validation error returns 422
        using (var badResp = await client.GetAsync("/api/tasks?status=BogusStatus"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badResp.StatusCode);
        }

        // 3. Native HTTP /mcp tools: assign_task, query_tasks, get_active_work, claim_task
        var mcpQuery = await CallMcpToolAsync(client, "query_tasks", new { worker = "Joel Fuller", status = "InProgress" });
        Assert.Equal(1, mcpQuery.GetProperty("total").GetInt32());
        Assert.Equal(taskId, mcpQuery.GetProperty("items")[0].GetProperty("id").GetInt32());

        var mcpActive = await CallMcpToolAsync(client, "get_active_work", new { projectId });
        Assert.Equal(1, mcpActive.GetProperty("totals").GetProperty("activeClaimCount").GetInt32());

        // Release via REST then re-assign + release cleanly via MCP
        using (var releaseResp = await client.PostAsJsonAsync($"/api/tasks/{taskId}/release", new { actor = "Joel Fuller" }))
        {
            Assert.Equal(HttpStatusCode.OK, releaseResp.StatusCode);
            var releasedBody = await releaseResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Joel Fuller", releasedBody.GetProperty("assignee").GetString());
            Assert.Equal(JsonValueKind.Null, releasedBody.GetProperty("claimedBy").ValueKind);
        }

        var mcpAssign = await CallMcpToolAsync(client, "assign_task", new
        {
            taskId,
            assignee = "fleet-worker",
            actor = "Joel Fuller",
            claim = true,
            startWork = true
        });
        Assert.Equal("fleet-worker", mcpAssign.GetProperty("assignee").GetString());
        Assert.Equal("fleet-worker", mcpAssign.GetProperty("claimedBy").GetString());
        Assert.True(mcpAssign.GetProperty("isClaimActive").GetBoolean());
    }

    private static (int TaskA, int TaskB) SeedTwoTasks(SqliteTestFactory f, string? secondAssignee)
    {
        using var db = f.CreateDbContext();
        var project = new Project { Name = "Seed" };
        var feature = new Feature { Name = "F", Project = project };
        var taskA = new TaskItem { Name = "Task A", Feature = feature, Status = WorkStatus.Todo };
        var taskB = new TaskItem { Name = "Task B", Feature = feature, Status = WorkStatus.Todo, Assignee = secondAssignee };
        db.AddRange(taskA, taskB);
        db.SaveChanges();
        return (taskA.Id, taskB.Id);
    }

    private static int SeedSingleTask(SqliteTestFactory f, string? assignee)
    {
        using var db = f.CreateDbContext();
        var project = new Project { Name = "Seed" };
        var feature = new Feature { Name = "F", Project = project };
        var task = new TaskItem { Name = "Task", Feature = feature, Status = WorkStatus.Todo, Assignee = assignee };
        db.Add(task);
        db.SaveChanges();
        return task.Id;
    }

    private static async Task<WebApplication> StartHostAsync(SqliteFileTestFactory factory)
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
            .WithToolsFromAssembly(typeof(KanbanMcpTools).Assembly);

        var app = builder.Build();
        app.MapApiEndpoints();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonElement> CallMcpToolAsync(HttpClient client, string name, object arguments)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Content = new StringContent(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = Random.Shared.Next(100, 999999),
            method = "tools/call",
            @params = new { name, arguments }
        }), Encoding.UTF8, "application/json");

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var raw = await resp.Content.ReadAsStringAsync();
        var dataLine = raw
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
        var json = dataLine is not null ? dataLine["data:".Length..].TrimStart() : raw;
        using var rpcDoc = JsonDocument.Parse(json);
        var result = rpcDoc.RootElement.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isErr) && isErr.GetBoolean(), result.ToString());
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        using var inner = JsonDocument.Parse(text);
        return inner.RootElement.Clone();
    }

    private sealed class ThrowOnSaveFactory(SqliteTestFactory inner) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new ThrowOnSaveContext(inner.Options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult<AppDbContext>(new ThrowOnSaveContext(inner.Options));
    }

    private sealed class ThrowOnSaveContext(DbContextOptions<AppDbContext> options) : AppDbContext(options)
    {
        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("simulated audit failure");
    }
}
