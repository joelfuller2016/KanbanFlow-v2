using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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

public sealed class FleetAssignAndPreviewTests
{
    [Fact]
    public async Task ConcurrentHeartbeatsDoNotReturnSqliteLockFailures()
    {
        using var factory = new SqliteFileTestFactory(commandTimeoutSeconds: 5);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var posts = Enumerable.Range(0, 12).Select(i => client.PostAsJsonAsync("/api/fleet/heartbeat", new
        {
            machineName = i % 2 == 0 ? "Dell" : "TDesk",
            cpuPercent = 10 + i,
            freeRamGiB = 8,
            freeDiskGiB = 40,
            claudeProcesses = 1,
            codexProcesses = 0
        }));
        var responses = await Task.WhenAll(posts);
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        await using var db = factory.CreateDbContext();
        Assert.Equal(2, await db.FleetPcHeartbeats.CountAsync());
    }

    [Fact]
    public async Task MachineIdOnlyTelemetryDerivesMachineNameFromPcPrefix()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var response = await client.PostAsJsonAsync("/api/fleet/heartbeat", new
        {
            machineId = "pc:Dell",
            claudeProcesses = 2,
            codexProcesses = 1,
            cpuPercent = 41.5,
            freeRamGiB = 12.2,
            freeDiskGiB = 80,
            engineStatus = "ok",
            worktreeBranch = "cursor/work",
            rateLimited = false
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var db = factory.CreateDbContext();
        var row = Assert.Single(await db.FleetPcHeartbeats.ToListAsync());
        Assert.Equal("Dell", row.MachineName);
        Assert.Equal(2, row.ClaudeProcesses);
        Assert.Equal(1, row.CodexProcesses);

        var live = await client.GetFromJsonAsync<JsonElement>("/api/fleet/heartbeats?projectId=1");
        var machines = live.GetProperty("machines");
        Assert.Contains(machines.EnumerateArray(), m =>
            m.GetProperty("name").GetString() == "Dell"
            && m.GetProperty("fromHeartbeat").GetBoolean()
            && m.GetProperty("reachable").GetBoolean());
    }

    [Fact]
    public async Task AssignClaimReleaseAutoAndLeaseConflictRoundTrip()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId, taskId, otherId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Fleet assign", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem { Name = "Assignable", Status = WorkStatus.Todo, Feature = feature };
            var other = new TaskItem { Name = "Second", Status = WorkStatus.Todo, Feature = feature };
            db.AddRange(project, feature, task, other);
            await db.SaveChangesAsync();
            projectId = project.Id;
            taskId = task.Id;
            otherId = other.Id;
        }

        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new("pc:GamingPC", "GamingPC"));
        await store.UpsertAsync(new("pc:GamingPC", projectId, 2, 1, ["Claude", "Codex"], true));
        await store.UpsertAsync(new("pc:OtherPC", projectId, 1, 0, ["Claude", "Codex"], true));
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new("GamingPC", 20, 10, 50, 0, 1, null, null, null, false, "ok", null), default);

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var assigned = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:GamingPC",
            engine = "codex",
            laneId = "GP-codex-2",
            actor = "BrewTopia Grok Bot",
            mode = "assign",
            prUrl = "https://github.com/brew/topia/pull/12",
            issueUrl = "https://github.com/brew/topia/issues/9"
        });
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        using var assignedDoc = JsonDocument.Parse(await assigned.Content.ReadAsStringAsync());
        Assert.Equal(taskId, assignedDoc.RootElement.GetProperty("taskId").GetInt32());
        Assert.Equal("pc:GamingPC", assignedDoc.RootElement.GetProperty("machineId").GetString());
        Assert.Equal("GP-codex-2", assignedDoc.RootElement.GetProperty("laneId").GetString());
        Assert.Equal("GamingPC · Codex · GP-codex-2", assignedDoc.RootElement.GetProperty("assignee").GetString());
        Assert.True(assignedDoc.RootElement.GetProperty("leaseId").GetInt32() > 0);

        var conflict = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:OtherPC",
            engine = "claude",
            laneId = "claude-1",
            actor = "other",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var conflictDoc = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync());
        Assert.True(conflictDoc.RootElement.TryGetProperty("holder", out _));

        var claimed = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:GamingPC",
            engine = "codex",
            laneId = "GP-codex-2",
            actor = "BrewTopia Grok Bot",
            mode = "claim"
        });
        Assert.Equal(HttpStatusCode.OK, claimed.StatusCode);
        using var claimedDoc = JsonDocument.Parse(await claimed.Content.ReadAsStringAsync());
        Assert.Equal("InProgress", claimedDoc.RootElement.GetProperty("status").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.Include(t => t.Attachments).SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.InProgress, task.Status);
            Assert.Equal("GamingPC · Codex · GP-codex-2", task.Assignee);
            // The slot's evidence keeps the typed machine, which the text of the assignee leaves out.
            Assert.All(await db.FleetSlotEvents.Where(e => e.Kind == "claim").ToListAsync(),
                e => Assert.Equal(("pc:GamingPC", "GP-codex-2", (int?)taskId), (e.MachineId, e.LaneId, e.TaskId)));
            Assert.NotEmpty(await db.FleetSlotEvents.Where(e => e.Kind == "claim").ToListAsync());
            Assert.Contains(task.Attachments, a => a.SourceUrl != null && a.SourceUrl.Contains("/pull/12"));
            Assert.Contains(task.Attachments, a => a.SourceUrl != null && a.SourceUrl.Contains("/issues/9"));
        }

        var released = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:GamingPC",
            laneId = "GP-codex-2",
            actor = "BrewTopia Grok Bot",
            mode = "release"
        });
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);

        var auto = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = otherId,
            machineId = "auto",
            engine = "codex",
            actor = "BrewTopia Grok Bot",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.OK, auto.StatusCode);
        using var autoDoc = JsonDocument.Parse(await auto.Content.ReadAsStringAsync());
        Assert.Equal("pc:GamingPC", autoDoc.RootElement.GetProperty("machineId").GetString());

        var filled = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:GamingPC",
            engine = "codex",
            laneId = "GP-codex-1",
            actor = "BrewTopia Grok Bot",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.OK, filled.StatusCode);

        int thirdId;
        await using (var db = factory.CreateDbContext())
        {
            var feature = await db.Features.SingleAsync();
            var third = new TaskItem { Name = "No capacity", Status = WorkStatus.Todo, FeatureId = feature.Id };
            db.Tasks.Add(third);
            await db.SaveChangesAsync();
            thirdId = third.Id;
        }

        var none = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = thirdId,
            machineId = "auto",
            engine = "codex",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, none.StatusCode);
    }

    [Fact]
    public async Task InvalidAssignLinksLeaveTheCardUnclaimed()
    {
        using var factory = new SqliteFileTestFactory();
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Fleet links", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem { Name = "Unclaimed", Status = WorkStatus.Todo, Feature = feature };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var response = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:GamingPC",
            engine = "codex",
            laneId = "GP-codex-1",
            actor = "tester",
            mode = "claim",
            prUrl = "https://github.com/brew/topia/pull/12",
            issueUrl = "not-a-github-url"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.Include(t => t.Attachments).SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.True(string.IsNullOrWhiteSpace(task.Assignee));
            Assert.True(string.IsNullOrWhiteSpace(task.ClaimedBy));
            Assert.Empty(task.Attachments);
            Assert.Empty(await db.FleetTaskLeases.ToListAsync());
        }
    }

    [Fact]
    public async Task ReassignTransfersTheLeaseWhileOrdinaryAssignStillConflicts()
    {
        using var factory = new SqliteFileTestFactory();
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Fleet reassign", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem { Name = "Held", Status = WorkStatus.Todo, Feature = feature };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }

        var store = new FleetAssignmentStore(factory);
        await using (var db = factory.CreateDbContext())
        {
            var projectId = await db.Projects.Select(p => p.Id).SingleAsync();
            await store.UpsertAsync(new("pc:GamingPC", projectId, 2, 1, ["Claude", "Codex"], true));
            await store.UpsertAsync(new("pc:Dell", projectId, 2, 1, ["Claude", "Codex"], true));
        }

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var assigned = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:GamingPC",
            engine = "codex",
            laneId = "GP-codex-1",
            actor = "holder",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);

        var conflict = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "claude",
            laneId = "De-claude-1",
            actor = "other",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var reassigned = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "claude",
            laneId = "De-claude-1",
            actor = "Fleet UI",
            mode = "reassign"
        });
        Assert.Equal(HttpStatusCode.OK, reassigned.StatusCode);
        using var doc = JsonDocument.Parse(await reassigned.Content.ReadAsStringAsync());
        Assert.Equal("pc:Dell", doc.RootElement.GetProperty("machineId").GetString());
        Assert.Equal("De-claude-1", doc.RootElement.GetProperty("laneId").GetString());
        Assert.Equal("Dell · Claude · De-claude-1", doc.RootElement.GetProperty("assignee").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var lease = Assert.Single(await db.FleetTaskLeases.ToListAsync());
            Assert.Equal("pc:Dell", lease.MachineId);
            Assert.Equal("De-claude-1", lease.LaneId);
        }
    }

    [Fact]
    public async Task MissingLaneIdAllocatesTheLowestUnusedLane()
    {
        using var factory = new SqliteFileTestFactory();
        int firstId, secondId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Fleet lanes", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Name = "Work", Project = project };
            var first = new TaskItem { Name = "One", Status = WorkStatus.Todo, Feature = feature };
            var second = new TaskItem { Name = "Two", Status = WorkStatus.Todo, Feature = feature };
            db.AddRange(project, feature, first, second);
            await db.SaveChangesAsync();
            firstId = first.Id;
            secondId = second.Id;
        }

        var store = new FleetAssignmentStore(factory);
        await using (var db = factory.CreateDbContext())
        {
            var projectId = await db.Projects.Select(p => p.Id).SingleAsync();
            await store.UpsertAsync(new("pc:GamingPC", projectId, 2, 1, ["Claude", "Codex"], true));
        }

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var firstResponse = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = firstId,
            machineId = "pc:GamingPC",
            engine = "codex",
            actor = "tester",
            mode = "assign"
        });
        var secondResponse = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = secondId,
            machineId = "pc:GamingPC",
            engine = "codex",
            actor = "tester",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        using var firstDoc = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        using var secondDoc = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync());
        Assert.Equal("Ga-codex-1", firstDoc.RootElement.GetProperty("laneId").GetString());
        Assert.Equal("Ga-codex-2", secondDoc.RootElement.GetProperty("laneId").GetString());
    }

    [Fact]
    public async Task AutoAssignSkipsIneligibleMachines()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId, taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Fleet auto", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem
            {
                Name = "Needs Codex",
                Status = WorkStatus.Todo,
                Feature = feature,
                AssignedRole = "backend",
                RequiredCapabilities = "[\"codex\"]"
            };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            projectId = project.Id;
            taskId = task.Id;
        }

        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new("pc:Birch", "Birch",
            [new("claude", "2.1.0", "ok", true)], ["backend"], "claude"));
        await store.HeartbeatAsync(new("pc:Cedar", "Cedar",
            [new("codex", "0.9", "ok", true)], ["backend"], "codex"));
        await store.UpsertAsync(new("pc:Birch", projectId, 4, 9, ["Claude", "Codex"], true, ["backend"]));
        await store.UpsertAsync(new("pc:Cedar", projectId, 2, 1, ["Claude", "Codex"], true, ["backend"]));
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new("Birch", 10, 8, 40, 1, 0, null, null, null, false, "ok", null), default);
        await beats.RecordAsync(new("Cedar", 10, 8, 40, 0, 1, null, null, null, false, "ok", null), default);

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var auto = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "auto",
            engine = "codex",
            actor = "tester",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.OK, auto.StatusCode);
        using var doc = JsonDocument.Parse(await auto.Content.ReadAsStringAsync());
        Assert.Equal("pc:Cedar", doc.RootElement.GetProperty("machineId").GetString());
    }

    [Fact]
    public async Task ExplicitAssignRejectsMachinesAtMaxLanesAndAllowsSameMachineReassign()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId, firstId, secondId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Fleet capacity", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Name = "Work", Project = project };
            var firstTask = new TaskItem { Name = "One", Status = WorkStatus.Todo, Feature = feature };
            var secondTask = new TaskItem { Name = "Two", Status = WorkStatus.Todo, Feature = feature };
            db.AddRange(project, feature, firstTask, secondTask);
            await db.SaveChangesAsync();
            projectId = project.Id;
            firstId = firstTask.Id;
            secondId = secondTask.Id;
        }

        var store = new FleetAssignmentStore(factory);
        await store.UpsertAsync(new("pc:GamingPC", projectId, 1, 1, ["Claude", "Codex"], true));

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var firstResponse = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = firstId,
            machineId = "pc:GamingPC",
            engine = "codex",
            actor = "tester",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        var overflow = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = secondId,
            machineId = "pc:GamingPC",
            engine = "codex",
            actor = "tester",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, overflow.StatusCode);

        var unassigned = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = secondId,
            machineId = "pc:Dell",
            engine = "codex",
            actor = "tester",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unassigned.StatusCode);

        var sameMachine = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = firstId,
            machineId = "pc:GamingPC",
            engine = "claude",
            actor = "Fleet UI",
            mode = "reassign"
        });
        Assert.Equal(HttpStatusCode.OK, sameMachine.StatusCode);
        using var doc = JsonDocument.Parse(await sameMachine.Content.ReadAsStringAsync());
        Assert.Equal("pc:GamingPC", doc.RootElement.GetProperty("machineId").GetString());
        Assert.Equal("Ga-claude-1", doc.RootElement.GetProperty("laneId").GetString());
    }

    [Fact]
    public async Task WorkPreviewKeepsTheLatestImagePerLaneAndServesIt()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

        var first = await client.PostAsJsonAsync("/api/fleet/work-preview", new
        {
            machineId = "pc:GamingPC",
            laneId = "GP-codex-2",
            kind = "screenshot",
            summaryText = "first",
            imageBase64 = Convert.ToBase64String(png),
            contentType = "image/png"
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await client.PostAsJsonAsync("/api/fleet/work-preview", new
        {
            machineId = "pc:GamingPC",
            laneId = "GP-codex-2",
            kind = "terminal",
            summaryText = "latest",
            terminalTail = "npm test",
            imageBase64 = Convert.ToBase64String(png),
            contentType = "image/png"
        });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            var row = Assert.Single(await db.FleetWorkPreviews.ToListAsync());
            Assert.Equal("latest", row.SummaryText);
            Assert.Equal("terminal", row.Kind);
        }

        // An address with another revision was drawn for other output, so it shows nothing instead of this.
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync("/api/fleet/work-preview/" + Uri.EscapeDataString("pc:GamingPC") + "/GP-codex-2?v=1")).StatusCode);
        var image = await client.GetAsync("/api/fleet/work-preview/" + Uri.EscapeDataString("pc:GamingPC") + "/GP-codex-2");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal(png, await image.Content.ReadAsByteArrayAsync());

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("pc:GamingPC"), "machineId");
        form.Add(new StringContent("GP-codex-2"), "laneId");
        form.Add(new StringContent("text"), "kind");
        form.Add(new StringContent("Working on issue #4214"), "summaryText");
        var textOnly = await client.PostAsync("/api/fleet/work-preview", form);
        Assert.Equal(HttpStatusCode.OK, textOnly.StatusCode);
        var meta = await client.GetAsync("/api/fleet/work-preview/" + Uri.EscapeDataString("pc:GamingPC") + "/GP-codex-2");
        Assert.Equal(HttpStatusCode.OK, meta.StatusCode);
        Assert.Contains("Working on issue #4214", await meta.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WorkPreviewAndHeartbeatDecodeUtf8AndRepairMojibake()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var utf8 = await client.PostAsync("/api/fleet/work-preview", new StringContent(
            """{"machineId":"pc:Dell","laneId":"lane-a","kind":"text","summaryText":"A–H","terminalTail":"wait—now"}""",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, utf8.StatusCode);
        var utf8Meta = await client.GetFromJsonAsync<JsonElement>("/api/fleet/work-preview/" + Uri.EscapeDataString("pc:Dell") + "/lane-a");
        Assert.Equal("A–H", utf8Meta.GetProperty("summaryText").GetString());
        Assert.Equal("wait—now", utf8Meta.GetProperty("terminalTail").GetString());

        var broken = await client.PostAsync("/api/fleet/work-preview", new StringContent(
            """{"machineId":"pc:Dell","laneId":"lane-b","kind":"text","summaryText":"AΓÇôH","terminalTail":"itΓÇÖs â€“ done"}""",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, broken.StatusCode);
        var brokenMeta = await client.GetFromJsonAsync<JsonElement>("/api/fleet/work-preview/" + Uri.EscapeDataString("pc:Dell") + "/lane-b");
        Assert.Equal("AΓÇôH", brokenMeta.GetProperty("summaryText").GetString());
        Assert.Equal("itΓÇÖs â€“ done", brokenMeta.GetProperty("terminalTail").GetString());
        Assert.Equal("A–H", FleetText.Repair(brokenMeta.GetProperty("summaryText").GetString()));
        Assert.Equal("it’s – done", FleetText.Repair(brokenMeta.GetProperty("terminalTail").GetString()));

        var heartbeat = await client.PostAsync("/api/fleet/heartbeat", new StringContent(
            """{"machineName":"Dell","engineStatus":"AΓÇôH","worktreeBranch":"cursor/paylocity"}""",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
        var reported = await heartbeat.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("AΓÇôH", reported.GetProperty("engineStatus").GetString());
        Assert.Equal("A–H", FleetText.Repair(reported.GetProperty("engineStatus").GetString()));
    }

    [Fact]
    public async Task HeartbeatKeepsTheLeaseActorWhenItContainsAMojibakeSequence()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Actor lease", ReadinessPolicy = ReadinessPolicy.Off };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem { Name = "Held", Status = WorkStatus.Todo, Feature = feature };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }

        const string actor = "runnerâ€“1";
        var acquired = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease", new { actor });
        Assert.Equal(HttpStatusCode.OK, acquired.StatusCode);

        var heartbeat = await client.PostAsync("/api/fleet/heartbeat", new StringContent(
            "{\"machineName\":\"Dell\",\"cardId\":" + taskId + ",\"actor\":\"runnerâ€“1\",\"engineStatus\":\"AΓÇôH\"}",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
        var reported = await heartbeat.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(actor, reported.GetProperty("actor").GetString());
        Assert.Equal(JsonValueKind.Object, reported.GetProperty("lease").ValueKind);
        Assert.Equal(actor, reported.GetProperty("lease").GetProperty("claimedBy").GetString());

        var renewed = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease/heartbeat", new { actor });
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
    }

    [Fact]
    public async Task WorkPreviewClearsTheCardWhenTheLaneSendsNoCard()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var (seededId, _) = await SeedLinkedPreviewAsync(factory);

        // taskId omitted: the stored card stays.
        var omitted = await client.PostAsJsonAsync("/api/fleet/work-preview", new
        {
            machineId = "pc:T00FJLE", laneId = "claude-4", kind = "terminal", terminalTail = "same lane"
        });
        Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
        await using (var db = factory.CreateDbContext())
            Assert.Equal(seededId, Assert.Single(await db.FleetWorkPreviews.ToListAsync()).TaskId);

        // taskId sent as null: the lane has no card, so the old card is cleared.
        var cleared = await client.PostAsync("/api/fleet/work-preview", new StringContent(
            "{\"machineId\":\"pc:T00FJLE\",\"laneId\":\"claude-4\",\"taskId\":null,\"kind\":\"terminal\",\"terminalTail\":\"nightfix7473c | no linked card\"}",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        await using (var db = factory.CreateDbContext())
            Assert.Null(Assert.Single(await db.FleetWorkPreviews.ToListAsync()).TaskId);
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("\"\"")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("99999999999")]
    [InlineData("true")]
    [InlineData("{}")]
    public async Task WorkPreviewRejectsAMalformedJsonTaskIdAndKeepsTheStoredPreview(string taskIdJson)
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var (seededId, _) = await SeedLinkedPreviewAsync(factory);

        var response = await client.PostAsync("/api/fleet/work-preview", PreviewJson(taskIdJson));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("taskId must be a positive integer", await response.Content.ReadAsStringAsync());
        await AssertStoredPreviewAsync(factory, seededId, "older lane");
    }

    [Theory]
    [InlineData("taskId", "{seeded}", "TaskId", "null")]
    [InlineData("taskId", "null", "TaskId", "{seeded}")]
    [InlineData("taskId", "{seeded}", "TaskId", "{other}")]
    [InlineData("taskId", "{other}", "TaskId", "{seeded}")]
    [InlineData("taskId", "{seeded}", "taskId", "null")]
    [InlineData("taskId", "null", "taskId", "null")]
    public async Task WorkPreviewRejectsARepeatedJsonTaskIdAndKeepsTheStoredPreview(
        string firstName, string firstValue, string secondName, string secondValue)
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var (seededId, otherId) = await SeedLinkedPreviewAsync(factory);
        string Value(string value) => value.Replace("{seeded}", seededId.ToString()).Replace("{other}", otherId.ToString());

        using var body = new StringContent(
            "{\"machineId\":\"pc:T00FJLE\",\"laneId\":\"claude-4\",\"" + firstName + "\":" + Value(firstValue)
            + ",\"" + secondName + "\":" + Value(secondValue)
            + ",\"kind\":\"terminal\",\"terminalTail\":\"new content\"}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/fleet/work-preview", body);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("taskId must be sent only once", await response.Content.ReadAsStringAsync());
        await AssertStoredPreviewAsync(factory, seededId, "older lane");
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData(" ")]
    [InlineData("2\0")]
    public async Task WorkPreviewRejectsAMalformedMultipartTaskIdAndKeepsTheStoredPreview(string taskId)
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var (seededId, _) = await SeedLinkedPreviewAsync(factory);

        using var form = PreviewForm(taskId);
        var response = await client.PostAsync("/api/fleet/work-preview", form);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("taskId must be a positive integer", await response.Content.ReadAsStringAsync());
        await AssertStoredPreviewAsync(factory, seededId, "older lane");
    }

    [Fact]
    public async Task WorkPreviewMultipartKeepsTheCardWhenOmittedReplacesItWhenValidAndClearsItWhenEmpty()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var (seededId, otherId) = await SeedLinkedPreviewAsync(factory);

        using var omitted = PreviewForm(null);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/fleet/work-preview", omitted)).StatusCode);
        await AssertStoredPreviewAsync(factory, seededId, "new content");

        using var valid = PreviewForm(otherId.ToString());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/fleet/work-preview", valid)).StatusCode);
        await AssertStoredPreviewAsync(factory, otherId, "new content");

        using var empty = PreviewForm("");
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/fleet/work-preview", empty)).StatusCode);
        await AssertStoredPreviewAsync(factory, null, "new content");
    }

    [Fact]
    public async Task WorkPreviewRejectsAFutureCaptureTimeAndKeepsTheStoredPreview()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var (seededId, _) = await SeedLinkedPreviewAsync(factory);

        var response = await client.PostAsJsonAsync("/api/fleet/work-preview", new
        {
            machineId = "pc:T00FJLE", laneId = "claude-4", taskId = (int?)null, kind = "terminal", terminalTail = "new content",
            capturedAt = DateTimeOffset.UtcNow.AddDays(1)
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("capturedAt", await response.Content.ReadAsStringAsync());
        await AssertStoredPreviewAsync(factory, seededId, "older lane");
    }

    [Fact]
    public async Task ThePreviewTablePatchKeepsOldRowsAndRunsTwice()
    {
        using var factory = new SqliteFileTestFactory();
        var (seededId, _) = await SeedLinkedPreviewAsync(factory);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE FleetWorkPreviews DROP COLUMN TaskIdSent");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE FleetWorkPreviews DROP COLUMN TaskIdAt");
            FleetWorkPreviewSchema.EnsureSchema(db);
            FleetWorkPreviewSchema.EnsureSchema(db);
            var row = await db.FleetWorkPreviews.AsNoTracking().SingleAsync();
            Assert.Equal((seededId, false, null), (row.TaskId, row.TaskIdSent, row.TaskIdAt));
        }
        var saved = await new FleetWorkPreviewStore(factory, TimeProvider.System).UpsertAsync(
            new("pc:T00FJLE", "claude-4", seededId, "terminal", null, "again", null, null, null, null));
        Assert.True(saved.TaskIdSent);
        Assert.Equal(saved.CapturedAt, saved.TaskIdAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskScopedWorkPreviewUsesTheUrlCardOverTheBodyCard(bool multipart)
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var (seededId, otherId) = await SeedLinkedPreviewAsync(factory);

        // The body names the seeded card, then no card; the URL card wins both times.
        foreach (var bodyId in new[] { seededId.ToString(), null })
        {
            using HttpContent body = multipart ? PreviewForm(bodyId ?? "") : PreviewJson(bodyId ?? "null");
            var response = await client.PostAsync($"/api/tasks/{otherId}/work-preview", body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await AssertStoredPreviewAsync(factory, otherId, "new content");
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    [InlineData(-1, true)]
    public async Task TaskScopedWorkPreviewRejectsANonpositiveUrlIdAndKeepsTheStoredPreview(int routeId, bool multipart)
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var (seededId, _) = await SeedLinkedPreviewAsync(factory);

        // A valid body card does not rescue an invalid URL id.
        using HttpContent body = multipart ? PreviewForm(seededId.ToString()) : PreviewJson(seededId.ToString());
        var response = await client.PostAsync($"/api/tasks/{routeId}/work-preview", body);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        await AssertStoredPreviewAsync(factory, seededId, "older lane");
    }

    private static async Task<(int SeededId, int OtherId)> SeedLinkedPreviewAsync(SqliteFileTestFactory factory)
    {
        await using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Feature", Project = new Project { Name = "Preview test" } };
        var seeded = new TaskItem { Name = "Older lane card", Feature = feature };
        var other = new TaskItem { Name = "Other card", Feature = feature };
        db.Tasks.AddRange(seeded, other);
        await db.SaveChangesAsync();
        db.FleetWorkPreviews.Add(new FleetWorkPreview
        {
            MachineId = "pc:T00FJLE", LaneId = "claude-4", TaskId = seeded.Id, Kind = "terminal",
            TerminalTail = "older lane", CapturedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return (seeded.Id, other.Id);
    }

    private static async Task AssertStoredPreviewAsync(SqliteFileTestFactory factory, int? taskId, string terminalTail)
    {
        await using var db = factory.CreateDbContext();
        var row = Assert.Single(await db.FleetWorkPreviews.ToListAsync());
        Assert.Equal(taskId, row.TaskId);
        Assert.Equal(terminalTail, row.TerminalTail);
    }

    private static StringContent PreviewJson(string taskIdJson) => new(
        "{\"machineId\":\"pc:T00FJLE\",\"laneId\":\"claude-4\",\"taskId\":" + taskIdJson
        + ",\"kind\":\"terminal\",\"terminalTail\":\"new content\"}", Encoding.UTF8, "application/json");

    private static MultipartFormDataContent PreviewForm(string? taskId)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent("pc:T00FJLE"), "machineId" },
            { new StringContent("claude-4"), "laneId" },
            { new StringContent("terminal"), "kind" },
            { new StringContent("new content"), "terminalTail" }
        };
        if (taskId is not null)
            form.Add(new StringContent(taskId), "taskId");
        return form;
    }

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
        builder.Services.AddSingleton<AzureVmDiscovery>();
        builder.Services.AddSingleton<FleetLiveComposer>();
        builder.Services.AddSingleton<IGitHubReadClient, GitHubHttpReadClient>();
        builder.Services.AddSingleton<IGitHubRepoAllowlist, GitHubRepoAllowlist>();
        builder.Services.AddSingleton<GitHubReadCache>();
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetLiveService>();
        builder.Services.AddScoped<FleetWorkPreviewStore>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<WorkerLeaseService>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-assign-{Guid.NewGuid():N}");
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
            FleetWorkPreviewSchema.EnsureSchema(context);
        }
        app.MapFleetEndpoints();
        app.MapFleetWorkerEndpoints(mapWorkerLeaseAcquireAndHeartbeat: false);
        await app.StartAsync();
        return app;
    }
}
