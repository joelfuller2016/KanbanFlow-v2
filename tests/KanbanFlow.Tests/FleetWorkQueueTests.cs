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
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests;

public sealed class FleetWorkQueueTests
{
    [Fact]
    public async Task QueueAndLiveApiReportWorkerExpiryAndRecoveryForAssignedProject()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, first, second) = await SeedProjectAsync(factory, "Waiting for workers", 2);
        var (otherProject, _, _) = await SeedProjectAsync(factory, "Elsewhere", 1);
        var assignments = new FleetAssignmentStore(factory);
        await assignments.UpsertAsync(new("pc:Birch", projectId, 1));
        await assignments.UpsertAsync(new("pc:Elsewhere", otherProject, 1));
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var app = await StartAsync(factory, clock: clock);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var queueUrl = $"/api/projects/{projectId}/fleet-queue";
        (await client.PostAsJsonAsync(queueUrl, new { taskIds = new[] { first, second } })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/fleet/heartbeat", new { machineName = "Elsewhere" })).EnsureSuccessStatusCode();

        async Task<JsonElement> WorkerAsync()
        {
            var live = await client.GetFromJsonAsync<JsonElement>("/api/fleet/live");
            return Assert.Single(live.GetProperty("machines").EnumerateArray(), m =>
                string.Equals("pc:Birch", m.GetProperty("machineId").GetString(), StringComparison.OrdinalIgnoreCase));
        }
        async Task<string?> ReasonAsync() =>
            (await client.GetFromJsonAsync<JsonElement>(queueUrl)).GetProperty("dispatchReason").GetString();

        var waiting = await client.GetFromJsonAsync<JsonElement>(queueUrl);
        Assert.Equal($"No online PC has a lane for project {projectId}.", waiting.GetProperty("dispatchReasonText").GetString());
        Assert.Equal("offline", (await WorkerAsync()).GetProperty("workerStatus").GetString());
        (await client.PostAsJsonAsync("/api/fleet/heartbeat", new { machineName = "birch" })).EnsureSuccessStatusCode();
        Assert.Null(await ReasonAsync());
        var runnable = await client.GetFromJsonAsync<JsonElement>(queueUrl);
        Assert.Equal($"Card #{first} is waiting for a dev runner to request build work.", runnable.GetProperty("dispatchReasonText").GetString());
        var online = await WorkerAsync();
        Assert.Equal("online", online.GetProperty("workerStatus").GetString());
        Assert.Equal(clock.GetUtcNow(), online.GetProperty("workerHeartbeatAt").GetDateTimeOffset());

        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal("offline", (await WorkerAsync()).GetProperty("workerStatus").GetString());
        Assert.Equal(FleetQueueReasons.NoOnlineLane, await ReasonAsync());
        (await client.PostAsJsonAsync("/api/fleet/heartbeat", new { machineName = "Birch", freeDiskGiB = 1 })).EnsureSuccessStatusCode();
        Assert.Equal(FleetQueueReasons.DiskLow, await ReasonAsync());
        (await client.PostAsJsonAsync("/api/fleet/heartbeat", new { machineName = "Birch", freeDiskGiB = 10 })).EnsureSuccessStatusCode();
        Assert.Null(await ReasonAsync());
        (await client.PostAsJsonAsync("/api/fleet/next", new { machineId = "pc:Birch", laneId = "Bi-codex-1", engine = "codex", projectId }))
            .EnsureSuccessStatusCode();
        Assert.Equal(FleetQueueReasons.LanesBusy, await ReasonAsync());
    }

    [Fact]
    public async Task NextIsAtomicWhenTwoLanesRace()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, _) = await SeedProjectAsync(factory, "Race", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var queued = await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskIds = new[] { firstId } });
        Assert.Equal(HttpStatusCode.OK, queued.StatusCode);

        var first = client.PostAsJsonAsync("/api/fleet/next", new { machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex" });
        var second = client.PostAsJsonAsync("/api/fleet/next", new { machineId = "pc:Dell", laneId = "De-codex-2", engine = "codex" });
        var responses = await Task.WhenAll(first, second);

        var bodies = await Task.WhenAll(responses.Select(async r => $"{(int)r.StatusCode}:{await r.Content.ReadAsStringAsync()}"));
        var summary = string.Join(" | ", bodies);
        Assert.True(responses.Count(r => r.StatusCode == HttpStatusCode.OK) == 1, summary);
        Assert.True(responses.Count(r => r.StatusCode == HttpStatusCode.NoContent) == 1, summary);

        var winner = responses.Single(r => r.StatusCode == HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await winner.Content.ReadAsStringAsync());
        Assert.Equal(firstId, doc.RootElement.GetProperty("taskId").GetInt32());

        await using var db = factory.CreateDbContext();
        Assert.Equal(1, await db.FleetTaskLeases.CountAsync());
        var item = Assert.Single(await db.FleetWorkQueueItems.Where(i => i.TaskId == firstId).ToListAsync());
        Assert.Equal(FleetWorkQueueStatuses.Dispatched, item.Status);
    }

    [Fact]
    public async Task NextHonorsTargetAndRoleFilters()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, claudeId, qaId) = await SeedProjectAsync(factory, "Targets", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await SeedMachineAsync(factory, projectId, "pc:Other", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskId = claudeId,
            target = new { engine = "claude", machineId = "pc:Dell" }
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskId = qaId,
            role = "qa",
            stage = "qa"
        })).StatusCode);

        var wrongEngine = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, wrongEngine.StatusCode);

        var qaMiss = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-claude-1", engine = "claude"
        });
        Assert.Equal(HttpStatusCode.OK, qaMiss.StatusCode);
        using var claudeDoc = JsonDocument.Parse(await qaMiss.Content.ReadAsStringAsync());
        Assert.Equal(claudeId, claudeDoc.RootElement.GetProperty("taskId").GetInt32());

        var qaHit = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "qa"
        });
        Assert.Equal(HttpStatusCode.OK, qaHit.StatusCode);
        using var qaDoc = JsonDocument.Parse(await qaHit.Content.ReadAsStringAsync());
        Assert.Equal(qaId, qaDoc.RootElement.GetProperty("taskId").GetInt32());
    }

    [Fact]
    public async Task NextReturns204WhenQueueIsEmpty()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, _, _) = await SeedProjectAsync(factory, "Empty", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var response = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("queue-empty", response.Headers.GetValues("X-Fleet-Queue-Reason").Single());
    }

    [Fact]
    public async Task ExpiredLeasePutsTheCardBackAtTheTop()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Expiry", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { firstId, secondId }
        })).StatusCode);

        var taken = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == firstId);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var items = view.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(firstId, items[0].GetProperty("taskId").GetInt32());
        Assert.Equal("queued", items[0].GetProperty("status").GetString());
        Assert.Equal(1, items[0].GetProperty("position").GetInt32());
        Assert.Equal(secondId, items[1].GetProperty("taskId").GetInt32());
    }

    [Fact]
    public async Task QueueOnlyRejectsUnqueuedBotClaims()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId, _) = await SeedProjectAsync(factory, "Queue only", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var rejected = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "codex",
            laneId = "De-codex-1",
            actor = "runner",
            mode = "claim"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        using var doc = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Contains("queue-only", doc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        var owner = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "codex",
            laneId = "De-codex-1",
            actor = "Fleet UI",
            mode = "claim",
            ownerAssigned = true
        });
        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
    }

    [Fact]
    public async Task MultiAddDedupesCardsAlreadyInTheQueue()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Dedupe", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var first = await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { firstId, secondId, firstId }
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.Equal(2, firstDoc.RootElement.GetProperty("queuedCount").GetInt32());

        var second = await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { firstId, secondId }
        });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var secondDoc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(2, secondDoc.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal("build", secondDoc.RootElement.GetProperty("items")[0].GetProperty("stage").GetString());
        Assert.Equal("dev", secondDoc.RootElement.GetProperty("items")[0].GetProperty("role").GetString());
        Assert.True(secondDoc.RootElement.GetProperty("queueOnly").GetBoolean());
        Assert.Equal(20, secondDoc.RootElement.GetProperty("maxInReview").GetInt32());
        Assert.False(secondDoc.RootElement.GetProperty("buildCapped").GetBoolean());
    }

    [Fact]
    public async Task NextWithholdsBuildItemsWhenReviewBacklogIsCapped()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, reviewId) = await SeedProjectAsync(factory, "Capped", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            var review = await db.Tasks.SingleAsync(t => t.Id == reviewId);
            review.Status = WorkStatus.Review;
            await db.SaveChangesAsync();
        }
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = reviewId, stage = "review", role = "reviewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var capped = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, capped.StatusCode);
        Assert.Equal("build-capped", capped.Headers.GetValues("X-Fleet-Queue-Reason").Single());

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.True(view.GetProperty("buildCapped").GetBoolean());
        Assert.Equal(1, view.GetProperty("inReviewCount").GetInt32());
        Assert.Equal("queued", view.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.True(view.GetProperty("capEstimateGitHubUnavailable").GetBoolean());
        Assert.Equal("Build capped: 1 in review / cap 1", view.GetProperty("dispatchReasonText").GetString());
    }

    [Fact]
    public async Task OldReviewCardsDoNotCapBuildWhenGitHubStatusIsUnavailable()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, reviewId) = await SeedProjectAsync(factory, "Estimate", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            var review = await db.Tasks.SingleAsync(t => t.Id == reviewId);
            review.Status = WorkStatus.Review;
            review.UpdatedAt = DateTime.UtcNow.AddDays(-30);
            await db.SaveChangesAsync();
        }
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.False(view.GetProperty("buildCapped").GetBoolean());
        Assert.Equal(0, view.GetProperty("inReviewCount").GetInt32());
        Assert.True(view.GetProperty("capEstimateGitHubUnavailable").GetBoolean());
    }

    [Fact]
    public async Task OldInReviewCardsDoNotCountTowardTheReviewCap()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, reviewId) = await SeedProjectAsync(factory, "Old reviews", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            var review = await db.Tasks.SingleAsync(t => t.Id == reviewId);
            review.Status = WorkStatus.Review;
            review.UpdatedAt = DateTime.UtcNow.AddDays(-40);
            await db.SaveChangesAsync();
        }
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.False(view.GetProperty("buildCapped").GetBoolean());
        Assert.Equal(0, view.GetProperty("inReviewCount").GetInt32());
    }

    [Fact]
    public async Task LeasedCardWithAnOpenPullRequestCountsTowardTheReviewCap()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, reviewId) = await SeedProjectAsync(factory, "Leased PR", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            var review = await db.Tasks.SingleAsync(t => t.Id == reviewId);
            review.Status = WorkStatus.Review;
            db.FleetTaskLeases.Add(new FleetTaskLease
            {
                TaskId = reviewId,
                MachineId = "pc:Dell",
                LaneId = "De-codex-2",
                Provider = "Codex",
                TtlSeconds = 600,
                AcquiredAt = DateTime.UtcNow,
                HeartbeatAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddMinutes(10)
            });
            db.ExternalWorkItemLinks.Add(new ExternalWorkItemLink
            {
                TaskId = reviewId,
                Provider = ExternalProvider.GitHub,
                RepositoryExternalId = "brew/topia",
                RepositoryOwner = "brew",
                RepositoryName = "topia",
                ExternalNumber = 12,
                Url = "https://github.com/brew/topia/pull/12"
            });
            await db.SaveChangesAsync();
        }
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var capped = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, capped.StatusCode);
        Assert.Equal("build-capped", capped.Headers.GetValues("X-Fleet-Queue-Reason").Single());

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.True(view.GetProperty("buildCapped").GetBoolean());
        Assert.Equal(1, view.GetProperty("inReviewCount").GetInt32());
    }

    [Fact]
    public async Task LeasedCardWithAnAttachedPullRequestCountsTowardTheReviewCap()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, reviewId) = await SeedProjectAsync(factory, "Attached PR", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            var review = await db.Tasks.SingleAsync(t => t.Id == reviewId);
            review.Status = WorkStatus.Review;
            db.FleetTaskLeases.Add(new FleetTaskLease
            {
                TaskId = reviewId,
                MachineId = "pc:Dell",
                LaneId = "De-codex-2",
                Provider = "Codex",
                TtlSeconds = 600,
                AcquiredAt = DateTime.UtcNow,
                HeartbeatAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddMinutes(10)
            });
            db.TaskAttachments.Add(new TaskAttachment
            {
                TaskItemId = reviewId,
                ExternalAttachmentId = "link-pr-12",
                SourceUrl = "https://github.com/brew/topia/pull/12",
                FileName = "PR 12",
                ContentType = TaskResourceService.LinkContentType,
                RelativePath = ""
            });
            await db.SaveChangesAsync();
        }
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var capped = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, capped.StatusCode);
        Assert.Equal("build-capped", capped.Headers.GetValues("X-Fleet-Queue-Reason").Single());

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.True(view.GetProperty("buildCapped").GetBoolean());
        Assert.Equal(1, view.GetProperty("inReviewCount").GetInt32());
    }

    [Fact]
    public async Task QueueReadDoesNotWaitForAColdGitHubPull()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, _, reviewId) = await SeedProjectAsync(factory, "Cold cache", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            db.FleetTaskLeases.Add(new FleetTaskLease
            {
                TaskId = reviewId,
                MachineId = "pc:Dell",
                LaneId = "De-codex-2",
                Provider = "Codex",
                TtlSeconds = 600,
                AcquiredAt = DateTime.UtcNow,
                HeartbeatAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddMinutes(10)
            });
            db.ExternalWorkItemLinks.Add(new ExternalWorkItemLink
            {
                TaskId = reviewId,
                Provider = ExternalProvider.GitHub,
                RepositoryExternalId = "brew/topia",
                RepositoryOwner = "brew",
                RepositoryName = "topia",
                ExternalNumber = 12,
                Url = "https://github.com/brew/topia/pull/12"
            });
            await db.SaveChangesAsync();
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(factory, new DelayGitHubClient(started, release));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Queue read waited {sw.Elapsed} on GitHub.");
        Assert.True(view.GetProperty("capEstimateGitHubUnavailable").GetBoolean());
        Assert.Equal(1, view.GetProperty("inReviewCount").GetInt32());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
    }

    [Fact]
    public async Task ReorderingBuildCardsKeepsQueuedReviewQaAndDeployInPlace()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstBuild, reviewId) = await SeedProjectAsync(factory, "Stage order", 2);
        int qaId, deployId, secondBuild;
        await using (var db = factory.CreateDbContext())
        {
            var featureId = (await db.Tasks.SingleAsync(t => t.Id == firstBuild)).FeatureId;
            qaId = await AddTaskAsync(db, featureId, "QA card");
            deployId = await AddTaskAsync(db, featureId, "Deploy card");
            secondBuild = await AddTaskAsync(db, featureId, "Second build");
            db.FleetCardBriefs.Add(new FleetCardBrief
            {
                TaskId = secondBuild, Goal = "Ship the card", FilesToTouch = "src/", TestPlan = "dotnet test",
                DoneWhen = "Tests pass", UpdatedBy = "owner"
            });
            await db.SaveChangesAsync();
        }
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        foreach (var (taskId, stage) in new[]
        {
            (firstBuild, "build"), (reviewId, "review"), (qaId, "qa"), (deployId, "deploy"), (secondBuild, "build")
        })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
                $"/api/projects/{projectId}/fleet-queue", new { taskId, stage })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/reorder",
            new { taskIds = new[] { secondBuild, firstBuild }, actor = "owner" })).StatusCode);

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var order = view.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("status").GetString() == "queued")
            .OrderBy(i => i.GetProperty("position").GetInt32())
            .Select(i => i.GetProperty("taskId").GetInt32())
            .ToArray();
        Assert.Equal(new[] { secondBuild, reviewId, qaId, deployId, firstBuild }, order);
    }

    [Fact]
    public async Task NextHandsOutBuildItemsWhenReviewBacklogIsUnderTheCap()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, _) = await SeedProjectAsync(factory, "Uncapped", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.False(next.Headers.Contains("X-Fleet-Queue-Reason"));
        using var doc = JsonDocument.Parse(await next.Content.ReadAsStringAsync());
        Assert.Equal(buildId, doc.RootElement.GetProperty("taskId").GetInt32());
        Assert.Equal("First", doc.RootElement.GetProperty("title").GetString());
        Assert.Equal("build", doc.RootElement.GetProperty("stage").GetString());
        Assert.Equal("dev", doc.RootElement.GetProperty("role").GetString());
        Assert.Equal("master", doc.RootElement.GetProperty("defaultBranch").GetString());
    }

    [Fact]
    public async Task NextStillHandsOutQaItemsWhenBuildIsCapped()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, qaId) = await SeedProjectAsync(factory, "Capped QA", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        int reviewId;
        await using (var db = factory.CreateDbContext())
        {
            var featureId = await db.Tasks.Where(t => t.Id == buildId).Select(t => t.FeatureId).SingleAsync();
            var review = new TaskItem { Name = "Already reviewing", Status = WorkStatus.Review, FeatureId = featureId };
            db.Tasks.Add(review);
            await db.SaveChangesAsync();
            reviewId = review.Id;
        }
        Assert.True(reviewId > 0);

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = reviewId, stage = "review", role = "reviewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = qaId, role = "qa", stage = "qa" })).StatusCode);

        var qa = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "qa"
        });
        Assert.Equal(HttpStatusCode.OK, qa.StatusCode);
        using var qaDoc = JsonDocument.Parse(await qa.Content.ReadAsStringAsync());
        Assert.Equal(qaId, qaDoc.RootElement.GetProperty("taskId").GetInt32());

        var build = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-2", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, build.StatusCode);
        Assert.Equal("build-capped", build.Headers.GetValues("X-Fleet-Queue-Reason").Single());
    }

    [Fact]
    public async Task FailedClaimKeepsTheCardQueuedAtItsOriginalPosition()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Rollback", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            var featureId = await db.Tasks.Where(t => t.Id == firstId).Select(t => t.FeatureId).SingleAsync();
            var blocker = new TaskItem { Name = "Blocker", Status = WorkStatus.Todo, FeatureId = featureId };
            db.Tasks.Add(blocker);
            await db.SaveChangesAsync();
            db.TaskDependencies.Add(new TaskDependency
            {
                ProjectId = projectId,
                TaskItemId = firstId,
                DependsOnTaskItemId = blocker.Id
            });
            await db.SaveChangesAsync();
        }

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { firstId, secondId }
        })).StatusCode);

        var failed = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var items = view.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(firstId, items[0].GetProperty("taskId").GetInt32());
        Assert.Equal("queued", items[0].GetProperty("status").GetString());
        Assert.Equal(1, items[0].GetProperty("position").GetInt32());
        Assert.Equal(secondId, items[1].GetProperty("taskId").GetInt32());
        Assert.Equal("queued", items[1].GetProperty("status").GetString());
        Assert.Equal(2, items[1].GetProperty("position").GetInt32());

        await using var check = factory.CreateDbContext();
        Assert.Empty(await check.FleetTaskLeases.ToListAsync());
        Assert.DoesNotContain(await check.FleetWorkQueueItems.ToListAsync(), i => i.Status == FleetWorkQueueStatuses.Done);
    }

    [Fact]
    public async Task QueueMutationsAreAuditedWithProjectAndTaskContext()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Audit", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { firstId, secondId },
            queuedBy = "owner"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue/reorder", new
        {
            taskIds = new[] { secondId, firstId },
            actor = "owner"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/api/projects/{projectId}/fleet-queue/{firstId}?actor=owner")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        })).StatusCode);

        await using var db = factory.CreateDbContext();
        var events = await db.ActivityEvents.AsNoTracking()
            .Where(e => e.EntityType == nameof(FleetWorkQueueItem) && e.ProjectId == projectId)
            .OrderBy(e => e.Id)
            .ToListAsync();
        Assert.Contains(events, e => e.EventType == "FleetWorkQueueItemCreated" && e.TaskId == firstId);
        Assert.Contains(events, e => e.EventType == "FleetWorkQueueItemCreated" && e.TaskId == secondId);
        Assert.Contains(events, e => e.EventType == "FleetWorkQueueItemUpdated" && e.TaskId == firstId);
        Assert.Contains(events, e => e.EventType == "FleetWorkQueueItemUpdated" && e.TaskId == secondId);
        Assert.All(events, e => Assert.Equal(projectId, e.ProjectId));
        Assert.All(events, e => Assert.True(e.TaskId is > 0));
    }

    [Fact]
    public async Task NextSkipsCardsTheMachineCannotRun()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, blockedId, openId) = await SeedProjectAsync(factory, "Eligibility", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        var assignments = new FleetAssignmentStore(factory);
        await assignments.HeartbeatAsync(new("pc:Dell", "Dell",
            [new("claude", Available: true), new("codex", Available: false)],
            ["backend"]));
        await using (var db = factory.CreateDbContext())
        {
            var blocked = await db.Tasks.SingleAsync(t => t.Id == blockedId);
            blocked.RequiredCapabilities = "[\"codex\"]";
            blocked.AssignedRole = "qa";
            await db.SaveChangesAsync();
        }

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { blockedId, openId }
        })).StatusCode);

        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        using var doc = JsonDocument.Parse(await next.Content.ReadAsStringAsync());
        Assert.Equal(openId, doc.RootElement.GetProperty("taskId").GetInt32());

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var items = view.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, i => i.GetProperty("taskId").GetInt32() == blockedId
            && i.GetProperty("status").GetString() == "queued");
        Assert.Contains(items, i => i.GetProperty("taskId").GetInt32() == openId
            && i.GetProperty("status").GetString() == "dispatched");
    }

    [Fact]
    public async Task ReconcileIgnoresAnOlderReleasedLeaseWhenTheCurrentDispatchExpires()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId, _) = await SeedProjectAsync(factory, "Lease match", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        var first = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", PacketBody(taskId))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "codex",
            laneId = "De-codex-1",
            actor = "runner",
            mode = "release"
        })).StatusCode);

        var second = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "reviewer"
        });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var secondDoc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var currentLeaseId = secondDoc.RootElement.GetProperty("leaseId").GetInt32();

        await using (var db = factory.CreateDbContext())
        {
            var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == taskId);
            Assert.Equal(currentLeaseId, lease.Id);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
            Assert.Contains(await db.FleetTaskLeaseHistories.Where(h => h.TaskId == taskId).ToListAsync(),
                h => h.EndReason == "released" && h.LeaseId != currentLeaseId);
        }

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(view.GetProperty("items").EnumerateArray());
        Assert.Equal(taskId, item.GetProperty("taskId").GetInt32());
        Assert.Equal("queued", item.GetProperty("status").GetString());
        Assert.Equal(1, item.GetProperty("position").GetInt32());
    }

    [Fact]
    public async Task ExpiredDispatchRequeueClearsTheTaskClaim()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId, _) = await SeedProjectAsync(factory, "Expired claim", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        var first = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            var claimed = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.False(string.IsNullOrWhiteSpace(claimed.ClaimedBy));
            Assert.NotNull(claimed.ClaimedAt);
            // A newer lane already holds the card. Expiry of the old dispatch must not clear it.
            claimed.ClaimedBy = "Dell · Codex · De-codex-2";
            claimed.ClaimedAt = DateTime.UtcNow;
            var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == taskId);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var heldView = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.Equal("queued", Assert.Single(heldView.GetProperty("items").EnumerateArray()).GetProperty("status").GetString());
        await using (var db = factory.CreateDbContext())
        {
            var held = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal("Dell · Codex · De-codex-2", held.ClaimedBy);
            Assert.NotNull(held.ClaimedAt);
            Assert.Equal(WorkStatus.InProgress, held.Status);
            held.ClaimedBy = null;
            held.ClaimedAt = null;
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        })).StatusCode);
        await using (var db = factory.CreateDbContext())
        {
            var claimed = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Contains("De-codex-1", claimed.ClaimedBy);
            var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == taskId);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(view.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", item.GetProperty("status").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var released = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Null(released.ClaimedBy);
            Assert.Null(released.ClaimedAt);
        }

        var second = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-2", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(taskId, doc.RootElement.GetProperty("taskId").GetInt32());
        Assert.Equal("De-codex-2", doc.RootElement.GetProperty("laneId").GetString());
    }

    [Fact]
    public async Task OwnerLaneTransferKeepsTheQueueItemDispatched()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId, _) = await SeedProjectAsync(factory, "Lane transfer", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        var first = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstLeaseId = firstDoc.RootElement.GetProperty("leaseId").GetInt32();

        var moved = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "codex",
            laneId = "De-codex-2",
            actor = "owner",
            mode = "reassign"
        });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        using var movedDoc = JsonDocument.Parse(await moved.Content.ReadAsStringAsync());
        var movedLeaseId = movedDoc.RootElement.GetProperty("leaseId").GetInt32();
        Assert.NotEqual(firstLeaseId, movedLeaseId);

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(view.GetProperty("items").EnumerateArray());
        Assert.Equal("dispatched", item.GetProperty("status").GetString());
        Assert.Equal("De-codex-2", item.GetProperty("dispatchedLaneId").GetString());
        Assert.Equal(movedLeaseId, item.GetProperty("dispatchedLeaseId").GetInt32());

        await using (var db = factory.CreateDbContext())
        {
            var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == taskId);
            Assert.Equal(movedLeaseId, lease.Id);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var afterExpiry = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var requeued = Assert.Single(afterExpiry.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", requeued.GetProperty("status").GetString());
        Assert.Equal(1, requeued.GetProperty("position").GetInt32());
    }

    [Fact]
    public async Task ReconcileRetiresQueuedCardsAlreadyInReviewOrDone()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, reviewId, doneId) = await SeedProjectAsync(factory, "Queued finish", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { reviewId, doneId }
        })).StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            (await db.Tasks.SingleAsync(t => t.Id == reviewId)).Status = WorkStatus.Review;
            (await db.Tasks.SingleAsync(t => t.Id == doneId)).Status = WorkStatus.Done;
            await db.SaveChangesAsync();
        }

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.Empty(view.GetProperty("items").EnumerateArray());
        Assert.Equal(0, view.GetProperty("queuedCount").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskId = reviewId,
            stage = "review",
            role = "reviewer"
        })).StatusCode);
        var reviewQueue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var reviewItem = Assert.Single(reviewQueue.GetProperty("items").EnumerateArray());
        Assert.Equal(reviewId, reviewItem.GetProperty("taskId").GetInt32());
        Assert.Equal("queued", reviewItem.GetProperty("status").GetString());
        Assert.Equal("review", reviewItem.GetProperty("stage").GetString());
    }

    [Fact]
    public async Task Next204ExplainsWhyNothingMatched()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Reasons", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = firstId })).StatusCode);

        var unassigned = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", projectId
        });
        Assert.Equal(HttpStatusCode.NoContent, unassigned.StatusCode);
        Assert.Equal("machine-not-assigned", unassigned.Headers.GetValues("X-Fleet-Queue-Reason").Single());

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.Equal("machine-not-assigned", view.GetProperty("dispatchReason").GetString());
        Assert.Equal("No PC assigned to this project", view.GetProperty("dispatchReasonText").GetString());

        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue",
            new { taskId = secondId, target = new { engine = "claude" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync(
            $"/api/projects/{projectId}/fleet-queue/{firstId}")).StatusCode);

        var engineMiss = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, engineMiss.StatusCode);
        Assert.Equal("engine-mismatch", engineMiss.Headers.GetValues("X-Fleet-Queue-Reason").Single());

        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync(
            $"/api/projects/{projectId}/fleet-queue/{secondId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue",
            new { taskId = firstId, role = "qa", stage = "qa" })).StatusCode);

        var roleMiss = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, roleMiss.StatusCode);
        Assert.Equal("role-mismatch", roleMiss.Headers.GetValues("X-Fleet-Queue-Reason").Single());
    }

    [Fact]
    public async Task BoardReviewCardsDoNotCountTowardTheBuildCap()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, _) = await SeedProjectAsync(factory, "Board review", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using (var db = factory.CreateDbContext())
        {
            var featureId = await db.Tasks.Where(t => t.Id == buildId).Select(t => t.FeatureId).SingleAsync();
            db.Tasks.Add(new TaskItem { Name = "Historic review", Status = WorkStatus.Review, FeatureId = featureId });
            await db.SaveChangesAsync();
        }

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.False(view.GetProperty("buildCapped").GetBoolean());
        Assert.Equal(0, view.GetProperty("inReviewCount").GetInt32());

        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task QueueAcceptsAgyAndGsdTargetEngines()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Engines", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue",
            new { taskId = firstId, target = new { engine = "agy" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue",
            new { taskId = secondId, engine = "gsd" })).StatusCode);

        var rejected = await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue",
            new { taskId = firstId, target = new { engine = "gpt" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);

        var agy = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-agy-1", engine = "agy"
        });
        Assert.Equal(HttpStatusCode.OK, agy.StatusCode);
        using var agyDoc = JsonDocument.Parse(await agy.Content.ReadAsStringAsync());
        Assert.Equal(firstId, agyDoc.RootElement.GetProperty("taskId").GetInt32());

        var gsd = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-gsd-1", engine = "gsd"
        });
        Assert.Equal(HttpStatusCode.OK, gsd.StatusCode);
        using var gsdDoc = JsonDocument.Parse(await gsd.Content.ReadAsStringAsync());
        Assert.Equal(secondId, gsdDoc.RootElement.GetProperty("taskId").GetInt32());
    }

    [Fact]
    public async Task NextReturnsResolvedRepositoryAndCardFields()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Repos", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == projectId);
            project.RepositoryName = "joelfuller2016/KanbanFlow-v2";
            var firstCard = await db.Tasks.SingleAsync(t => t.Id == firstId);
            firstCard.Description = "Work lives in repo:joelfuller2016/gsd-workflow for this card.";
            await db.SaveChangesAsync();
        }

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings",
            new { defaultBranch = "main", repositoryName = "joelfuller2016/KanbanFlow-v2" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/tasks/{secondId}/repository",
            new { repository = "joelfuller2016/other-repo", actor = "owner" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskIds = new[] { firstId, secondId } })).StatusCode);

        var first = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.Equal(firstId, firstDoc.RootElement.GetProperty("taskId").GetInt32());
        Assert.Equal("First", firstDoc.RootElement.GetProperty("title").GetString());
        Assert.Equal("Work lives in repo:joelfuller2016/gsd-workflow for this card.",
            firstDoc.RootElement.GetProperty("description").GetString());
        Assert.Equal("Ship the card", firstDoc.RootElement.GetProperty("brief").GetProperty("goal").GetString());
        Assert.Equal("build", firstDoc.RootElement.GetProperty("stage").GetString());
        Assert.Equal("dev", firstDoc.RootElement.GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, firstDoc.RootElement.GetProperty("handoffId").ValueKind);
        Assert.Equal("joelfuller2016/gsd-workflow", firstDoc.RootElement.GetProperty("repository").GetString());
        Assert.Equal("main", firstDoc.RootElement.GetProperty("defaultBranch").GetString());

        var secondNext = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-2", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, secondNext.StatusCode);
        using var secondDoc = JsonDocument.Parse(await secondNext.Content.ReadAsStringAsync());
        Assert.Equal("joelfuller2016/other-repo", secondDoc.RootElement.GetProperty("repository").GetString());
        Assert.Equal("main", secondDoc.RootElement.GetProperty("defaultBranch").GetString());
    }

    [Fact]
    public async Task NextFallsBackToProjectRepositoryUrlWhenDisplayNameIsShort()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, _) = await SeedProjectAsync(factory, "Url fallback", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == projectId);
            project.RepositoryName = "service";
            project.RepositoryUrl = "https://github.com/joelfuller2016/gsd-workflow";
            var card = await db.Tasks.SingleAsync(t => t.Id == firstId);
            card.Description = "Ship repo:joelfuller2016/lane-";
            await db.SaveChangesAsync();
        }

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = firstId })).StatusCode);

        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        using var doc = JsonDocument.Parse(await next.Content.ReadAsStringAsync());
        Assert.Equal("joelfuller2016/lane-", doc.RootElement.GetProperty("repository").GetString());
    }

    private static async Task<(int ProjectId, int FirstId, int SecondId)> SeedProjectAsync(
        SqliteFileTestFactory factory, string name, int cards)
    {
        await using var db = factory.CreateDbContext();
        FleetWorkQueueSchema.EnsureSchema(db);
        FleetHandoffPipelineSchema.EnsureSchema(db);
        var project = new Project { Name = name, ReadinessPolicy = ReadinessPolicy.Off, FleetQueueOnly = true };
        var feature = new Feature { Name = "Work", Project = project };
        var first = new TaskItem { Name = "First", Status = WorkStatus.Todo, Feature = feature };
        db.AddRange(project, feature, first);
        TaskItem? second = null;
        if (cards > 1)
        {
            second = new TaskItem { Name = "Second", Status = WorkStatus.Todo, Feature = feature };
            db.Tasks.Add(second);
        }
        await db.SaveChangesAsync();
        db.FleetCardBriefs.Add(new FleetCardBrief
        {
            TaskId = first.Id, Goal = "Ship the card", FilesToTouch = "src/", TestPlan = "dotnet test",
            DoneWhen = "Tests pass", UpdatedBy = "owner"
        });
        if (second != null)
        {
            db.FleetCardBriefs.Add(new FleetCardBrief
            {
                TaskId = second.Id, Goal = "Ship the card", FilesToTouch = "src/", TestPlan = "dotnet test",
                DoneWhen = "Tests pass", UpdatedBy = "owner"
            });
        }
        await db.SaveChangesAsync();
        return (project.Id, first.Id, second?.Id ?? first.Id);
    }

    private static async Task SeedMachineAsync(SqliteFileTestFactory factory, int projectId, string machineId, int lanes)
    {
        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new(machineId, machineId[3..]));
        await store.UpsertAsync(new(machineId, projectId, lanes, 1, ["Claude", "Codex"], true));
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new(machineId[3..], 10, 8, 40, 1, 1, null, null, null, false, "ok", null), default);
    }

    private static async Task<int> AddTaskAsync(AppDbContext db, int featureId, string name)
    {
        var task = new TaskItem { Name = name, Status = WorkStatus.Todo, FeatureId = featureId };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();
        return task.Id;
    }

    private static async Task<WebApplication> StartAsync(SqliteFileTestFactory factory, IGitHubReadClient? github = null,
        TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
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
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetLiveService>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetWorkQueueStore>();
        if (github is not null)
        {
            builder.Services.AddSingleton(github);
            builder.Services.AddSingleton<IGitHubRepoAllowlist>(GitHubRepoAllowlist.AllowAll);
            builder.Services.AddSingleton<GitHubReadCache>();
        }
        builder.Services.AddScoped<FleetWorkQueueService>();
        builder.Services.AddScoped<FleetHandoffStore>();
        builder.Services.AddScoped<FleetCardEventStore>();
        builder.Services.AddScoped<FleetHandoffPipelineService>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-queue-{Guid.NewGuid():N}");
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
        await app.StartAsync();
        return app;
    }

    private static object PacketBody(int taskId) => new
    {
        machineId = "pc:Dell",
        agentName = "De-codex-1",
        summary = $"Built card {taskId}",
        branch = $"cursor/card-{taskId}",
        prUrl = "https://github.com/joelfuller2016/KanbanFlow-v2/pull/718",
        worktreePath = $"/tmp/wt-{taskId}",
        testsRun = "dotnet test: passed",
        whatsLeft = "Review",
        risks = "None known",
        howToVerify = "Open the PR and run the gate",
        stage = "build",
        packet = true
    };

    private sealed class DelayGitHubClient(TaskCompletionSource started, TaskCompletionSource release) : IGitHubReadClient
    {
        public Task<string?> ResolveCredentialAsync(CancellationToken ct) => Task.FromResult<string?>("token");

        public async Task<string> GetAsync(string url, string? credential, CancellationToken ct)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            if (url.Contains("/pulls/", StringComparison.Ordinal))
                return """{"number":12,"title":"Open","html_url":"https://github.com/brew/topia/pull/12","state":"open","draft":false,"head":{"ref":"card","sha":"abc"}}""";
            return """{"total_count":0,"check_runs":[]}""";
        }
    }
}
