using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow.Tests;

public sealed class FleetHandoffPipelineTests
{
    [Fact]
    public async Task QueueBuildRequiresBrief()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory, withBrief: false);
        await using var app = await StartAsync(factory);
        using var client = Client(app);

        var rejected = await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        using var doc = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Contains("brief", doc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/fleet/cards/{taskId}/brief", BriefBody())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);

        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("Ship the card", bundle.GetProperty("brief").GetProperty("goal").GetString());
    }

    [Fact]
    public async Task PacketValidationRejectsMissingFieldsAndIssueUrls()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, taskId) = await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        using var client = Client(app);

        var missing = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", new
        {
            machineId = "pc:Dell",
            agentName = "lane",
            summary = "Did work",
            packet = true
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);

        var issue = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId) with
        {
            PrUrl = "https://github.com/joelfuller2016/KanbanFlow-v2/issues/1"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, issue.StatusCode);

        var saved = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId));
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("https://github.com/joelfuller2016/KanbanFlow-v2/pull/718",
            bundle.GetProperty("packet").GetProperty("prUrl").GetString());
        Assert.True(bundle.GetProperty("packet").GetProperty("packet").GetBoolean());
    }

    [Fact]
    public async Task ReviewMoveRequiresPacketAndPr()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        var blocked = await client.PatchAsJsonAsync($"/api/tasks/{taskId}/status", new { status = "Review", actor = "owner" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);
        var moved = await client.PatchAsJsonAsync($"/api/tasks/{taskId}/status", new { status = "Review", actor = "owner" });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
    }

    [Fact]
    public async Task ReleaseWithoutPacketIsRejectedAndAdvanceWalksStages()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        var release = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId, machineId = "pc:Dell", engine = "codex", laneId = "De-codex-1", actor = "runner", mode = "release"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, release.StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);
        var advanced = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "runner" });
        Assert.Equal(HttpStatusCode.OK, advanced.StatusCode);
        using var reviewDoc = JsonDocument.Parse(await advanced.Content.ReadAsStringAsync());
        Assert.Equal("review", reviewDoc.RootElement.GetProperty("stage").GetString());

        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("review", item.GetProperty("stage").GetString());
        Assert.Equal("reviewer", item.GetProperty("role").GetString());
        Assert.Equal(1, item.GetProperty("position").GetInt32());
    }

    [Fact]
    public async Task ReviewGateRequiresRecordedReviewAndChangesReturnToBuild()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");

        var blocked = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "reviewer" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/review", new
        {
            reviewer = "codex",
            verdict = "changes",
            notes = "Fix the packet tests.",
            actor = "codex"
        })).StatusCode);

        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("build", bundle.GetProperty("pipeline").GetProperty("stage").GetString());
        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("build", item.GetProperty("stage").GetString());
        Assert.Equal(1, item.GetProperty("position").GetInt32());
    }

    [Fact]
    public async Task ApprovedReviewAdvancesToQa()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/review", new
        {
            reviewer = "codex", verdict = "approved", notes = "Looks good", actor = "codex"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, "review"))).StatusCode);
        var advanced = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "reviewer" });
        Assert.Equal(HttpStatusCode.OK, advanced.StatusCode);
        using var doc = JsonDocument.Parse(await advanced.Content.ReadAsStringAsync());
        Assert.Equal("qa", doc.RootElement.GetProperty("stage").GetString());
    }

    [Fact]
    public async Task QaRunsOnTestOnlyAndFailureReturnsToBuild()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "qa");

        var prod = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/qa", new
        {
            environment = "PROD", passed = true, actor = "qa"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, prod.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/qa", new
        {
            environment = "TEST", passed = false, findings = "Button missing on TEST.", actor = "qa"
        })).StatusCode);
        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("build", bundle.GetProperty("pipeline").GetProperty("stage").GetString());
    }

    [Fact]
    public async Task QaPassAdvancesToDeploy()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "qa");

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/qa", new
        {
            environment = "TEST", passed = true, findings = "Passed on TEST", actor = "qa"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, "qa"))).StatusCode);
        var advanced = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "qa", environment = "TEST" });
        Assert.Equal(HttpStatusCode.OK, advanced.StatusCode);
        using var doc = JsonDocument.Parse(await advanced.Content.ReadAsStringAsync());
        Assert.Equal("deploy", doc.RootElement.GetProperty("stage").GetString());
    }

    [Fact]
    public async Task DeployRequiresOwnerApprovalAndRejectsBots()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "deploy");

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, "deploy"))).StatusCode);
        var blocked = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "deployer" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);

        var bot = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/approve-deploy", new
        {
            actor = "pc:Dell/De-codex-1", ownerApproved = true
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bot.StatusCode);

        var missingFlag = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/approve-deploy", new { actor = "owner" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingFlag.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/approve-deploy", new
        {
            actor = "owner", ownerApproved = true
        })).StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            Assert.Contains(db.ActivityEvents, e => e.EntityType == nameof(FleetCardPipeline) && e.Actor == "owner");
        }

        var advanced = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "owner" });
        Assert.Equal(HttpStatusCode.OK, advanced.StatusCode);
        using var doc = JsonDocument.Parse(await advanced.Content.ReadAsStringAsync());
        Assert.Equal("done", doc.RootElement.GetProperty("stage").GetString());

        var cleanup = await client.GetFromJsonAsync<JsonElement>("/api/fleet/cleanup?machineId=pc:Dell");
        var item = Assert.Single(cleanup.GetProperty("items").EnumerateArray());
        Assert.Equal(taskId, item.GetProperty("taskId").GetInt32());
        Assert.Equal($"/tmp/wt-{taskId}", item.GetProperty("worktreePath").GetString());
    }

    [Fact]
    public async Task ProjectPipelineQueryReportsStageStatusLanePrAndNeedsOwner()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        var queued = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/pipeline?projectId={projectId}");
        var queuedCard = Assert.Single(queued.GetProperty("cards").EnumerateArray());
        Assert.Equal(taskId, queuedCard.GetProperty("taskId").GetInt32());
        Assert.Equal("build", queuedCard.GetProperty("stage").GetString());
        Assert.Equal("queued", queuedCard.GetProperty("status").GetString());
        Assert.False(queuedCard.GetProperty("needsOwner").GetBoolean());
        Assert.True(queuedCard.TryGetProperty("lastStatus", out _));

        var taken = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);
        var dispatched = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/pipeline?projectId={projectId}");
        var dispatchedCard = Assert.Single(dispatched.GetProperty("cards").EnumerateArray());
        Assert.Equal("build", dispatchedCard.GetProperty("stage").GetString());
        Assert.Equal("dispatched", dispatchedCard.GetProperty("status").GetString());
        Assert.Equal("De-codex-1", dispatchedCard.GetProperty("lane").GetString());
        Assert.Equal("https://github.com/joelfuller2016/KanbanFlow-v2/pull/718", dispatchedCard.GetProperty("prUrl").GetString());

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "runner" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "reviewer"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/review", new
        {
            reviewer = "codex", verdict = "approved", notes = "ok", actor = "codex"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, "review"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "reviewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "qa"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/qa", new
        {
            environment = "TEST", passed = false, findings = "Button missing on TEST.", actor = "qa"
        })).StatusCode);
        var failed = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/pipeline?projectId={projectId}");
        var failedCard = Assert.Single(failed.GetProperty("cards").EnumerateArray());
        Assert.Equal("build", failedCard.GetProperty("stage").GetString());
        Assert.True(failedCard.GetProperty("needsOwner").GetBoolean());
        Assert.Equal("qa-failed", failedCard.GetProperty("needsOwnerReason").GetString());

        await AdvanceToAsync(client, projectId, taskId, "deploy");
        var pending = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/pipeline?projectId={projectId}");
        var pendingCard = Assert.Single(pending.GetProperty("cards").EnumerateArray());
        Assert.Equal("deploy", pendingCard.GetProperty("stage").GetString());
        Assert.True(pendingCard.GetProperty("needsOwner").GetBoolean());
        Assert.Equal("deploy-approval-pending", pendingCard.GetProperty("needsOwnerReason").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            task.WorkerBlocked = true;
            await db.SaveChangesAsync();
        }
        var blocked = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/pipeline?projectId={projectId}");
        Assert.Equal("blocked", Assert.Single(blocked.GetProperty("cards").EnumerateArray()).GetProperty("needsOwnerReason").GetString());

        var missing = await client.GetAsync("/api/fleet/pipeline");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        var unknown = await client.GetAsync("/api/fleet/pipeline?projectId=999999");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task CardTimelineStatusUpdatesSanitizeRateLimitAndSkipHeartbeats()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/fleet/cards/{taskId}/brief", new
        {
            goal = "Ship the card",
            filesToTouch = "src/",
            testPlan = "dotnet test",
            doneWhen = "- Gate is green\n- Packet posted",
            actor = "owner"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/heartbeat", new
        {
            machineName = "Dell", cpuPercent = 10, freeRamGiB = 8, freeDiskGiB = 40
        })).StatusCode);

        var update = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/update", new
        {
            laneId = "De-codex-1",
            machineId = "pc:Dell",
            actor = "De-codex-1",
            note = "<script>alert(1)</script>Working the brief",
            checklist = new[] { new { index = 0, done = true } },
            commits = new[] { new { sha = "abcdef123456", message = "Add pipeline query" } },
            prUrl = "https://github.com/joelfuller2016/KanbanFlow-v2/pull/718"
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        using var updated = JsonDocument.Parse(await update.Content.ReadAsStringAsync());
        Assert.Equal("Working the brief", updated.RootElement.GetProperty("lastStatus").GetString());
        Assert.Equal(1, updated.RootElement.GetProperty("completedCount").GetInt32());
        Assert.Equal(2, updated.RootElement.GetProperty("checklistCount").GetInt32());
        Assert.DoesNotContain("<", updated.RootElement.GetProperty("lastStatus").GetString());

        var limited = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/update", new
        {
            laneId = "De-codex-1", note = "Too soon", actor = "De-codex-1"
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        var board = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/activity");
        var kinds = board.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("kind").GetString()).ToArray();
        Assert.Contains("queued", kinds);
        Assert.Contains("claimed", kinds);
        Assert.Contains("status", kinds);
        Assert.Contains("commit", kinds);
        Assert.Contains("pr-opened", kinds);
        Assert.DoesNotContain(kinds, k => k != null && k.Contains("heartbeat", StringComparison.OrdinalIgnoreCase));

        var pipeline = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/pipeline?projectId={projectId}");
        var card = Assert.Single(pipeline.GetProperty("cards").EnumerateArray());
        Assert.Equal("Working the brief", card.GetProperty("lastStatus").GetString());
        Assert.Equal("De-codex-1", card.GetProperty("lastStatusActor").GetString());
    }

    [Fact]
    public async Task NextPrefersSameMachineAndSkipsDiskLow()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId, "pc:Dell");
        await SeedMachineAsync(factory, projectId, "pc:Other");
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");

        var other = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Other", laneId = "Ot-codex-1", engine = "codex", role = "reviewer"
        });
        Assert.Equal(HttpStatusCode.NoContent, other.StatusCode);

        var same = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "reviewer"
        });
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == taskId);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/heartbeat", new
        {
            machineName = "Other", freeDiskGiB = 1.2, cpuPercent = 10, freeRamGiB = 8
        })).StatusCode);

        var low = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Other", laneId = "Ot-codex-1", engine = "codex", role = "reviewer"
        });
        Assert.Equal(HttpStatusCode.NoContent, low.StatusCode);
        Assert.Equal("disk-low", low.Headers.GetValues("X-Fleet-Queue-Reason").Single());
    }

    private static async Task AdvanceToAsync(HttpClient client, int projectId, int taskId, string stage)
    {
        await QueueAndTakeAsync(client, projectId, taskId);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);
        if (stage == "build") return;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "runner" })).StatusCode);
        if (stage == "review") return;

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/review", new
        {
            reviewer = "codex", verdict = "approved", notes = "ok", actor = "codex"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, "review"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "reviewer" })).StatusCode);
        if (stage == "qa") return;

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/qa", new
        {
            environment = "TEST", passed = true, findings = "ok", actor = "qa"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, "qa"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "qa", environment = "TEST" })).StatusCode);
    }

    private static async Task QueueAndTakeAsync(HttpClient client, int projectId, int taskId)
    {
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    private static object BriefBody() => new
    {
        goal = "Ship the card", filesToTouch = "src/", testPlan = "dotnet test", doneWhen = "Tests pass", actor = "owner"
    };

    private static PacketRequest Packet(int taskId, string stage = "build") => new(
        "pc:Dell", "De-codex-1", $"Built card {taskId}", $"cursor/card-{taskId}",
        "https://github.com/joelfuller2016/KanbanFlow-v2/pull/718", $"/tmp/wt-{taskId}",
        "dotnet test: passed", "Next stage", "None known", "Open the PR", stage, true);

    private sealed record PacketRequest(
        string MachineId, string AgentName, string Summary, string Branch, string PrUrl, string WorktreePath,
        string TestsRun, string WhatsLeft, string Risks, string HowToVerify, string Stage, bool Packet);

    private static async Task<(int ProjectId, int TaskId)> SeedAsync(SqliteFileTestFactory factory, bool withBrief = true)
    {
        await using var db = factory.CreateDbContext();
        FleetWorkQueueSchema.EnsureSchema(db);
        FleetHandoffPipelineSchema.EnsureSchema(db);
        var project = new Project { Name = "Handoff", ReadinessPolicy = ReadinessPolicy.Off, FleetQueueOnly = true };
        var feature = new Feature { Name = "Work", Project = project };
        var task = new TaskItem { Name = "Card", Status = WorkStatus.Todo, Feature = feature };
        db.AddRange(project, feature, task);
        await db.SaveChangesAsync();
        if (withBrief)
        {
            db.FleetCardBriefs.Add(new FleetCardBrief
            {
                TaskId = task.Id, Goal = "Ship the card", FilesToTouch = "src/", TestPlan = "dotnet test",
                DoneWhen = "Tests pass", UpdatedBy = "owner"
            });
            await db.SaveChangesAsync();
        }
        return (project.Id, task.Id);
    }

    private static async Task SeedMachineAsync(SqliteFileTestFactory factory, int projectId, string machineId = "pc:Dell")
    {
        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new(machineId, machineId[3..]));
        await store.UpsertAsync(new(machineId, projectId, 2, 1, ["Claude", "Codex"], true));
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new(machineId[3..], 10, 8, 40, 1, 1, null, null, null, false, "ok", null), default);
    }

    private static HttpClient Client(WebApplication app) => new() { BaseAddress = new Uri(app.Urls.Single()) };

    private static async Task<WebApplication> StartAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString + ";Default Timeout=5"));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetWorkQueueStore>();
        builder.Services.AddScoped<FleetWorkQueueService>();
        builder.Services.AddScoped<FleetHandoffStore>();
        builder.Services.AddScoped<FleetCardEventStore>();
        builder.Services.AddScoped<FleetHandoffPipelineService>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-handoff-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        builder.Services.AddSingleton(new TaskAttachmentStorage(attachments));
        builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
        builder.Services.AddScoped<FleetAssignService>();
        builder.Services.AddLogging();
        var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var context = await db.CreateDbContextAsync();
            SchemaPatcher.EnsureFleetCoordinationTables(context);
            SchemaPatcher.EnsureFleetPhase3Schema(context);
            FleetWorkQueueSchema.EnsureSchema(context);
            FleetHandoffPipelineSchema.EnsureSchema(context);
        }
        app.MapFleetEndpoints();
        app.MapFleetQueueEndpoints();
        app.MapFleetHandoffEndpoints();
        app.MapTaskEndpoints();
        await app.StartAsync();
        return app;
    }
}
