using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed partial class FleetHandoffPipelineTests
{
    [Fact]
    public async Task HeartbeatPublishesOnlyValidWorkerLanesAndLegacyTelemetryStillWorks()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        const string route = "/api/fleet/heartbeat";
        (await client.PostAsJsonAsync(route, new { machineName = "LegacyPC", freeRamGiB = 12 })).EnsureSuccessStatusCode();
        var now = DateTimeOffset.UtcNow;
        (await client.PostAsJsonAsync(route, new
        {
            machineId = "pc:LaneHost", workerVersion = "2", lanesSchema = 1,
            lanes = new object[]
            {
                42, new { state = "idle" }, new { laneId = "bad", state = "other" },
                new { laneId = "bad2", state = "idle", provider = "<script>" },
                new { laneId = "bad3", state = "working", role = new string('a', 65) },
                new { laneId = "bad4", state = "working", phaseSince = "invalid" },
                new { laneId = "bot", state = "working", cardId = 7, leaseId = 8, provider = "codex",
                    role = "dev", phase = "tests", phaseSince = now, lastActivityAt = now }
            }
        })).EnsureSuccessStatusCode();
        var live = await client.GetFromJsonAsync<FleetLiveSnapshot>("/api/fleet/live");
        Assert.Empty(live!.Machines.Single(m => m.Name == "LegacyPC").Lanes);
        var pc = live.Machines.Single(m => m.Name == "LaneHost");
        var lane = Assert.Single(pc.Lanes);
        Assert.Equal("bot", lane.Name);
        Assert.Equal("working", lane.State);
        Assert.Equal("codex", lane.Provider);
        Assert.Equal("worker", lane.Source);
        Assert.Equal(7, lane.CardId);
        Assert.Equal(8, lane.LeaseId);
        Assert.Equal("tests", lane.Phase);
        Assert.Equal("dev", lane.Role);
        Assert.Equal("Tests", lane.Now);
        Assert.Equal("Open the PR", lane.Next);
        Assert.Null(lane.Plan);
        var status = await client.GetFromJsonAsync<FleetLaneStatus>("/api/fleet/lanes/pc:LaneHost/bot");
        Assert.Equal("codex", status!.Provider);
        Assert.Equal(lane.HeartbeatAt!.Value.UtcDateTime, status.HeartbeatAt);
        Assert.Null(status.Phase);
    }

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
        Assert.Equal(HttpStatusCode.OK, release.StatusCode);
        var queueAfterRelease = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var releasedItem = Assert.Single(queueAfterRelease.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", releasedItem.GetProperty("status").GetString());
        Assert.Equal("build", releasedItem.GetProperty("stage").GetString());
        await using (var db = factory.CreateDbContext())
            Assert.Equal(WorkStatus.Todo, (await db.Tasks.SingleAsync(t => t.Id == taskId)).Status);

        await QueueAndTakeAsync(client, projectId, taskId);
        var blockedAdvance = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "runner" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blockedAdvance.StatusCode);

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
    public async Task QaFailureEventNamesTheRepoAndTheCommand()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == projectId);
            project.RepositoryName = "joelfuller2016/gsd-workflow";
            await db.SaveChangesAsync();
        }
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "qa");

        const string findings = @"npm test in apps\gsd, exit 1, 374778 ms, pass 834 fail 1 skipped 4";
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/qa", new
        {
            environment = "TEST", passed = false, findings, actor = "qa"
        })).StatusCode);

        await using var check = factory.CreateDbContext();
        var qa = await check.FleetCardEvents.SingleAsync(e => e.TaskId == taskId && e.Kind == FleetCardEventKinds.Qa);
        Assert.Equal("QA failed on TEST: joelfuller2016/gsd-workflow: " + findings, qa.Message);
        var requeued = Assert.Single(await check.FleetCardEvents
            .Where(e => e.TaskId == taskId && e.Kind == FleetCardEventKinds.Requeued && e.Message.Contains("npm test"))
            .ToListAsync());
        Assert.Contains("joelfuller2016/gsd-workflow", requeued.Message);
        Assert.StartsWith("Requeued for build: joelfuller2016/gsd-workflow:", requeued.Message);
        var comment = Assert.Single(await check.TaskComments.Where(c => c.TaskItemId == taskId && c.Text.Contains("npm test")).ToListAsync());
        Assert.StartsWith("joelfuller2016/gsd-workflow:", comment.Text);
        var pipeline = await check.FleetCardPipelines.SingleAsync(p => p.TaskId == taskId);
        Assert.Equal(findings, pipeline.QaFindings);
    }

    [Fact]
    public async Task OlderQaFailureWithoutARepoStillRendersAndShowsTheProjectRepo()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == projectId);
            project.RepositoryName = "joelfuller2016/gsd-workflow";
            db.FleetCardEvents.Add(new FleetCardEvent
            {
                TaskId = taskId,
                Kind = FleetCardEventKinds.Qa,
                Actor = "tdesk-qa-1",
                Message = @"QA failed on TEST: npm test in apps\gsd, exit 1, 374778 ms, pass 834 fail 1 skipped 4",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var board = await new FleetCardEventStore(factory, TimeProvider.System, new TaskService(factory)).GetBoardAsync(taskId);
        var qa = Assert.Single(board.Events, e => e.Kind == FleetCardEventKinds.Qa);
        Assert.Equal(
            @"QA failed on TEST: joelfuller2016/gsd-workflow: npm test in apps\gsd, exit 1, 374778 ms, pass 834 fail 1 skipped 4",
            qa.Message);
        Assert.Equal(qa.Message, board.LastStatus);

        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == projectId);
            project.RepositoryName = null;
            await db.SaveChangesAsync();
        }
        var withoutRepo = await new FleetCardEventStore(factory, TimeProvider.System, new TaskService(factory)).GetBoardAsync(taskId);
        Assert.Equal(
            @"QA failed on TEST: npm test in apps\gsd, exit 1, 374778 ms, pass 834 fail 1 skipped 4",
            Assert.Single(withoutRepo.Events, e => e.Kind == FleetCardEventKinds.Qa).Message);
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

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(
            $"/api/fleet/cards/{taskId}/advance", new { actor = "owner" })).StatusCode);
        await SeedMergedDeploymentAsync(factory, taskId);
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
        Assert.InRange(limited.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        foreach (var phase in new[] { "pr-opened", "handoff", "review" })
        {
            var response = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/phase",
                new FleetPhaseWrite("pc:Dell", "De-codex-1", phase));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Equal("Review", FleetLaneDrawerModel.Step("handoff"));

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

    [Fact]
    public async Task PutTaskStatusReviewRequiresPacketAndPr()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        var blocked = await client.PutAsJsonAsync($"/api/tasks/{taskId}", new
        {
            name = "Card", status = "Review", actor = "owner"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        using var blockedDoc = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync());
        Assert.Contains("packet", blockedDoc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        await using (var db = factory.CreateDbContext())
        {
            Assert.NotEqual(WorkStatus.Review, (await db.Tasks.SingleAsync(t => t.Id == taskId)).Status);
            var queue = Assert.Single(db.FleetWorkQueueItems.Where(q => q.TaskId == taskId));
            Assert.Equal(FleetWorkQueueStatuses.Dispatched, queue.Status);
            Assert.Equal(FleetWorkQueueStages.Build, queue.Stage);
        }

        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("build", bundle.GetProperty("pipeline").GetProperty("stage").GetString());

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);
        var moved = await client.PutAsJsonAsync($"/api/tasks/{taskId}", new
        {
            name = "Card", status = "Review", actor = "owner"
        });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        await using (var db = factory.CreateDbContext())
            Assert.Equal(WorkStatus.Review, (await db.Tasks.SingleAsync(t => t.Id == taskId)).Status);
    }

    [Fact]
    public async Task AdvanceDoneRejectionKeepsDeployLeaseAndQueueDispatch()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "deploy");

        var taken = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "deployer"
        });
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, "deploy"))).StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            db.AcceptanceCriteria.Add(new AcceptanceCriterion
            {
                TaskItemId = taskId, Text = "Ship the card", Completed = false, SortOrder = 0
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/approve-deploy", new
        {
            actor = "owner", ownerApproved = true
        })).StatusCode);

        await SeedMergedDeploymentAsync(factory, taskId);
        var blocked = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "owner" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        using var blockedDoc = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync());
        Assert.Contains("acceptance", blockedDoc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/tasks/{taskId}/lease")).StatusCode);
        await using (var db = factory.CreateDbContext())
        {
            Assert.NotEqual(WorkStatus.Done, (await db.Tasks.SingleAsync(t => t.Id == taskId)).Status);
            var queue = Assert.Single(db.FleetWorkQueueItems.Where(q => q.TaskId == taskId && q.Stage == FleetWorkQueueStages.Deploy));
            Assert.Equal(FleetWorkQueueStatuses.Dispatched, queue.Status);
            Assert.Equal("deploy", (await db.FleetCardPipelines.SingleAsync(p => p.TaskId == taskId)).Stage);
        }

        await using (var db = factory.CreateDbContext())
        {
            var criterion = await db.AcceptanceCriteria.SingleAsync(c => c.TaskItemId == taskId);
            criterion.Completed = true;
            await db.SaveChangesAsync();
        }

        var advanced = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "owner" });
        Assert.Equal(HttpStatusCode.OK, advanced.StatusCode);
        using var doneDoc = JsonDocument.Parse(await advanced.Content.ReadAsStringAsync());
        Assert.Equal("done", doneDoc.RootElement.GetProperty("stage").GetString());
    }

    [Fact]
    public async Task DeleteLeaseClearsOutgoingClaimBeforeAdvancingStage()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        await using (var db = factory.CreateDbContext())
            Assert.False(string.IsNullOrWhiteSpace((await db.Tasks.SingleAsync(t => t.Id == taskId)).ClaimedBy));

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);
        var released = await client.DeleteAsync($"/api/tasks/{taskId}/lease?machineId=pc:Dell&laneId=De-codex-1");
        Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);

        await using (var db = factory.CreateDbContext())
            Assert.True(string.IsNullOrWhiteSpace((await db.Tasks.SingleAsync(t => t.Id == taskId)).ClaimedBy));

        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("review", bundle.GetProperty("pipeline").GetProperty("stage").GetString());

        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "reviewer"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task PipelineDoneRequiresReviewQaAndDeployApproval()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        var blocked = await client.PatchAsJsonAsync($"/api/tasks/{taskId}/status", new { status = "Done", actor = "owner" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        using var blockedDoc = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync());
        Assert.Contains("review", blockedDoc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        var tasks = new TaskService(factory);
        var drag = await Assert.ThrowsAsync<ValidationException>(() =>
            tasks.MoveOnBoardAsync(taskId, WorkStatus.Done, projectId, beforeTaskId: 0, actor: "owner"));
        Assert.Contains("review", drag.Message, StringComparison.OrdinalIgnoreCase);

        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("build", bundle.GetProperty("pipeline").GetProperty("stage").GetString());
        var cleanup = await client.GetFromJsonAsync<JsonElement>("/api/fleet/cleanup?machineId=pc:Dell");
        Assert.Empty(cleanup.GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);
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
            environment = "TEST", passed = true, findings = "ok", actor = "qa"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, "qa"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "qa", environment = "TEST" })).StatusCode);
        var pending = await client.PatchAsJsonAsync($"/api/tasks/{taskId}/status", new { status = "Done", actor = "owner" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, pending.StatusCode);
        using var pendingDoc = JsonDocument.Parse(await pending.Content.ReadAsStringAsync());
        Assert.Contains("Approve deploy", pendingDoc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/approve-deploy", new
        {
            actor = "owner", ownerApproved = true
        })).StatusCode);
        await SeedMergedDeploymentAsync(factory, taskId);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync($"/api/tasks/{taskId}/status", new { status = "Done", actor = "owner" })).StatusCode);
        var done = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("done", done.GetProperty("pipeline").GetProperty("stage").GetString());
        var ready = await client.GetFromJsonAsync<JsonElement>("/api/fleet/cleanup?machineId=pc:Dell");
        Assert.Equal(taskId, Assert.Single(ready.GetProperty("items").EnumerateArray()).GetProperty("taskId").GetInt32());
    }

    [Fact]
    public async Task LongHandoffSummaryRecordsFittedMilestoneWithoutLosingPacket()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, taskId) = await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        using var client = Client(app);

        var summary = new string('A', 3_000);
        var saved = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId) with { Summary = summary });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);

        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal(summary, bundle.GetProperty("packet").GetProperty("summary").GetString());

        var board = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/activity");
        var packetEvent = Assert.Single(board.GetProperty("events").EnumerateArray(), e => e.GetProperty("kind").GetString() == "packet");
        var message = packetEvent.GetProperty("message").GetString();
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.True(message!.Length <= 2_000);
        Assert.StartsWith("Handoff packet posted for build:", message);
    }

    [Fact]
    public async Task NextFallsBackWhenPreferredMachineAssignmentIsDisabled()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId, "pc:Dell");
        await SeedMachineAsync(factory, projectId, "pc:Other");
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");

        var store = new FleetAssignmentStore(factory);
        await store.UpsertAsync(new("pc:Dell", projectId, 2, 1, ["Claude", "Codex"], false));

        var fallback = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Other", laneId = "Ot-codex-1", engine = "codex", role = "reviewer"
        });
        Assert.Equal(HttpStatusCode.OK, fallback.StatusCode);
    }

    [Fact]
    public async Task BriefPanelClearsFieldsWhenSwitchingToACardWithoutABrief()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, withBriefId) = await SeedAsync(factory);
        int withoutBriefId;
        await using (var db = factory.CreateDbContext())
        {
            var feature = await db.Features.SingleAsync();
            var other = new TaskItem { Name = "No brief", Status = WorkStatus.Todo, FeatureId = feature.Id };
            db.Tasks.Add(other);
            await db.SaveChangesAsync();
            withoutBriefId = other.Id;
        }

        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-brief-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        try
        {
            await using var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton<IDbContextFactory<AppDbContext>>(factory)
                .AddSingleton(TimeProvider.System)
                .AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false })
                .AddSingleton<FleetHeartbeatStore>()
                .AddSingleton<FleetAssignmentStore>()
                .AddSingleton<ITaskService>(_ => new TaskService(factory))
                .AddSingleton(_ => new TaskAttachmentStorage(attachments))
                .AddSingleton<ITaskResourceService>(sp => new TaskResourceService(factory, sp.GetRequiredService<TaskAttachmentStorage>()))
                .AddSingleton<FleetHandoffStore>()
                .AddSingleton<FleetLeaseStore>()
                .AddSingleton<FleetWorkQueueStore>()
                .AddSingleton<FleetCardEventStore>()
                .AddSingleton<FleetHandoffPipelineService>()
                .BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var rendered = await renderer.Dispatcher.InvokeAsync(() =>
                renderer.RenderComponentAsync<FleetCardBriefPanel>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { [nameof(FleetCardBriefPanel.TaskId)] = withBriefId })));
            var first = await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
            Assert.Contains("Ship the card", first);

            var panel = GetBriefPanel(renderer, rendered);
            await renderer.Dispatcher.InvokeAsync(() => panel.SetParametersAsync(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(FleetCardBriefPanel.TaskId)] = withoutBriefId })));
            var second = await renderer.Dispatcher.InvokeAsync(rendered.ToHtmlString);
            Assert.DoesNotContain("Ship the card", second);
            Assert.DoesNotContain("src/", second);
            Assert.DoesNotContain("dotnet test", second);
            Assert.DoesNotContain("Tests pass", second);
        }
        finally
        {
            try { Directory.Delete(attachments, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task PacketTrueOnTaskHandoffsUpdatesPipelineAndCleanupMetadata()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        var saved = await client.PostAsJsonAsync($"/api/tasks/{taskId}/handoffs", Packet(taskId));
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        using var savedDoc = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        var handoffId = savedDoc.RootElement.GetProperty("id").GetInt32();

        var bundle = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal(handoffId, bundle.GetProperty("pipeline").GetProperty("lastHandoffId").GetInt32());
        Assert.Equal("pc:Dell", bundle.GetProperty("pipeline").GetProperty("preferredMachineId").GetString());
        Assert.Equal($"/tmp/wt-{taskId}", bundle.GetProperty("pipeline").GetProperty("worktreePath").GetString());
        Assert.Equal($"cursor/card-{taskId}", bundle.GetProperty("pipeline").GetProperty("branch").GetString());

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/advance", new { actor = "runner" })).StatusCode);
        var advanced = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("review", advanced.GetProperty("pipeline").GetProperty("stage").GetString());
    }

    private static FleetCardBriefPanel GetBriefPanel(
        HtmlRenderer renderer, Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent rendered)
    {
        var inner = typeof(HtmlRenderer).GetField("_passiveHtmlRenderer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
        var componentId = (int)typeof(Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent)
            .GetField("_componentId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rendered)!;
        var getState = inner.GetType().GetMethod("GetComponentState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(int)]);
        var state = getState!.Invoke(inner, [componentId])!;
        return (FleetCardBriefPanel)state.GetType().GetProperty("Component")!.GetValue(state)!;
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

    private static async Task<WebApplication> StartAsync(SqliteFileTestFactory factory, string? deployToken = null,
        IGitHubReadClient? gitHubClient = null, TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Configuration["Fleet:DeployCallbackToken"] = deployToken;
        if (gitHubClient is not null)
        {
            builder.Services.AddSingleton(gitHubClient);
            builder.Services.AddSingleton(GitHubRepoAllowlist.AllowAll);
            builder.Services.AddSingleton<GitHubReadCache>();
            builder.Services.AddScoped<FleetDeploymentStore>();
        }
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString + ";Default Timeout=5"));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(clock ?? TimeProvider.System);
        builder.Services.AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddSingleton<AzureVmDiscovery>();
        builder.Services.AddSingleton<FleetLiveComposer>();
        builder.Services.AddScoped<WorkerLeaseService>();
        builder.Services.AddScoped<WorkerActionService>();
        builder.Services.AddScoped<FleetLiveService>();
        builder.Services.AddScoped<FleetPhaseEventStore>();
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
        app.MapFleetPhaseEndpoints();
        app.MapFleetQueueEndpoints();
        app.MapFleetHandoffEndpoints();
        app.MapTaskEndpoints();
        await app.StartAsync();
        return app;
    }
}
