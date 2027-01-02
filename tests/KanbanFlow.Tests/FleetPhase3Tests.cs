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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetPhase3Tests
{
    [Fact]
    public void Phase3SchemaPatcherIsIdempotentOnFreshAndExistingDatabases()
    {
        using var db = new SqliteTestFactory();
        using var context = db.CreateDbContext();
        SchemaPatcher.EnsureFleetPhase3Schema(context);
        SchemaPatcher.EnsureFleetPhase3Schema(context);
        context.Database.OpenConnection();
        using var cmd = context.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Tasks') WHERE name IN ('AssignedRole','RequiredCapabilities','PreferredCli')";
        Assert.Equal(3L, (long)cmd.ExecuteScalar()!);
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='FleetTaskLeaseHistories'";
        Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public void RoutingNormalizesCliAliasesRolesAndEligibility()
    {
        Assert.Equal("agy", FleetRouting.NormalizeCli("Antigravity"));
        Assert.Equal("claude", FleetRouting.NormalizeCli("Claude"));
        Assert.Equal(["backend"], FleetRouting.NormalizeRoles(["Backend"]));
        Assert.Throws<ValidationException>(() => FleetRouting.NormalizeRole("design"));
        Assert.Throws<ValidationException>(() => FleetRouting.NormalizeCli("grok"));

        var card = new FleetCardRouting(1, 51, "backend", ["codex"], "codex");
        var missing = FleetRouting.Evaluate("pc:Birch",
            [new("claude", "Claude", "1.0", "ok", true)],
            ["frontend"], [], null, card);
        Assert.False(missing.Eligible);
        Assert.Contains(missing.Reasons, r => r.Contains("backend"));
        Assert.Contains(missing.Reasons, r => r.Contains("Codex"));

        var unreported = FleetRouting.Evaluate("pc:Cedar", [], ["any"], [], null, card);
        Assert.True(unreported.Eligible);

        var ok = FleetRouting.Evaluate("pc:Birch",
            [new("codex", "Codex", "0.9", "ok", true)],
            ["backend"], ["backend"], "codex", card);
        Assert.True(ok.Eligible);
        Assert.True(FleetRouting.TagsReferenceTask("build, task:42", 42));
        Assert.False(FleetRouting.TagsReferenceTask("task:7", 42));
    }

    [Fact]
    public async Task HeartbeatPersistsCapabilitiesAndKeepsThemWhenOmitted()
    {
        using var db = new SqliteTestFactory();
        using (var context = db.CreateDbContext())
        {
            context.Projects.Add(new Project { Id = 51, Name = "Roadmap" });
            context.SaveChanges();
        }
        var store = new FleetAssignmentStore(db);
        var first = await store.HeartbeatAsync(new("pc:Birch", "Birch",
            [new("claude", "2.1.0", "ok", true), new("agy", "1.0", "ok", true)],
            ["backend"], "claude"));
        Assert.Equal(2, first.Capabilities!.Count);
        Assert.Contains(first.Capabilities, c => c.Name == "agy" && c.Available);
        Assert.Equal(["backend"], first.Roles);
        Assert.Equal("claude", first.PreferredCli);

        var second = await store.HeartbeatAsync(new("pc:Birch"));
        Assert.Equal(2, second.Capabilities!.Count);
        Assert.Equal("claude", second.PreferredCli);

        var assignment = await store.UpsertAsync(new("pc:Birch", 51, 1, 0, ["Claude"], true, ["qa"], "codex"));
        Assert.Equal(["qa"], assignment.Roles);
        Assert.Equal("codex", assignment.PreferredCli);

        var kept = await store.UpsertAsync(new("pc:Birch", 51, 2));
        Assert.Equal(["qa"], kept.Roles);
        Assert.Equal("codex", kept.PreferredCli);
        Assert.Equal(2, kept.MaxLanes);
    }

    [Fact]
    public async Task LeaseAcquireHonorsRequiredCliAndRecordsHistory()
    {
        using var db = new SqliteTestFactory();
        int taskId;
        using (var context = db.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            var task = new TaskItem
            {
                Name = "Needs Codex", Feature = feature,
                AssignedRole = "backend", RequiredCapabilities = "[\"codex\"]"
            };
            context.Tasks.Add(task);
            context.SaveChanges();
            taskId = task.Id;
        }

        var assignments = new FleetAssignmentStore(db);
        await assignments.HeartbeatAsync(new("pc:Birch", Capabilities:
            [new("claude", Available: true), new("codex", Available: false)], Roles: ["backend"]));
        await assignments.HeartbeatAsync(new("pc:Cedar", Capabilities:
            [new("codex", Available: true)], Roles: ["backend"]));

        var leases = new FleetLeaseStore(db, TimeProvider.System, assignments);
        var refused = await Assert.ThrowsAsync<ValidationException>(() =>
            leases.AcquireAsync(taskId, new("pc:Birch", "claude-1", "Claude", 30)));
        Assert.Contains("Codex", refused.Message);

        var acquired = await leases.AcquireAsync(taskId, new("pc:Cedar", "codex-1", "Codex", 30));
        Assert.Equal("pc:Cedar", acquired.MachineId);
        await leases.ReleaseAsync(taskId, new("pc:Cedar", "codex-1"));
        var history = await leases.ListHistoryAsync(taskId);
        var past = Assert.Single(history);
        Assert.Equal("released", past.EndReason);
        Assert.Equal(30, past.TtlSeconds);
    }

    [Fact]
    public async Task CardActivityReturnsLeasesHandoffsVerifiersAndMemoryWithoutMissingTheCard()
    {
        using var db = new SqliteTestFactory();
        int taskId;
        using (var context = db.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            var task = new TaskItem { Name = "Activity", Feature = feature, AssignedRole = "qa" };
            context.Tasks.Add(task);
            context.SaveChanges();
            taskId = task.Id;
            context.TaskComments.Add(new TaskComment
            {
                TaskItemId = taskId, Text = "Verified on Birch", Author = "qa-1", Type = CommentType.Verification
            });
            context.SaveChanges();
        }

        var assignments = new FleetAssignmentStore(db);
        await assignments.HeartbeatAsync(new("pc:Birch", Roles: ["qa"]));
        var memory = new FleetProjectMemoryStore(db);
        await memory.CreateAsync(51, new("Ports", "API on 5123", AgentName: "claude-1", Tags: $"task:{taskId}", TaskId: taskId));
        await memory.CreateAsync(51, new("Unrelated", "Ignore", AgentName: "claude-1", Tags: "other"));
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-p3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        try
        {
            var handoffs = new FleetHandoffStore(db, new TaskResourceService(db, new TaskAttachmentStorage(attachments)), new TaskService(db));
            await handoffs.CreateAsync(taskId, new("pc:Birch", "claude-1", "Claude", "Ready for QA.", "Verify", null, null, null, "handoff"));
            var leases = new FleetLeaseStore(db, TimeProvider.System, assignments);
            await leases.AcquireAsync(taskId, new("pc:Birch", "claude-1", "Claude", 45));
            var routing = new FleetRoutingService(db, assignments);
            var activity = new FleetCardActivityStore(db, leases, handoffs, routing);
            var bundle = await activity.GetAsync(taskId);
            Assert.Equal("qa", bundle.Routing.AssignedRole);
            Assert.NotNull(bundle.ActiveLease);
            Assert.Single(bundle.Handoffs);
            Assert.Single(bundle.VerifierRounds);
            Assert.Single(bundle.MemoryNotes);
            Assert.Equal("Ports", bundle.MemoryNotes[0].Title);
        }
        finally
        {
            try { Directory.Delete(attachments, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Phase3RoutesHeartbeatRoutingAndActivityStayBackwardsCompatible()
    {
        using var factory = new SqliteFileTestFactory();
        int taskId;
        using (var db = factory.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            var task = new TaskItem { Name = "Route me", Feature = feature };
            db.Tasks.Add(task);
            db.SaveChanges();
            taskId = task.Id;
        }

        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-p3-api-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddSingleton<AzureVmDiscovery>();
        builder.Services.AddSingleton<FleetLiveComposer>();
        builder.Services.AddSingleton(new TaskAttachmentStorage(attachments));
        builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
        builder.Services.AddScoped<ITaskService>(_ => new TaskService(factory));
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetProjectMemoryStore>();
        builder.Services.AddScoped<FleetHandoffStore>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetLiveService>();
        builder.Services.AddScoped<FleetRoutingService>();
        builder.Services.AddScoped<FleetCardActivityStore>();
        await using var app = builder.Build();
        app.MapFleetEndpoints();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            var legacy = await client.PostAsJsonAsync("/api/fleet/assignments", new
            {
                machineId = "pc:Birch", projectId = 51, maxLanes = 1, providers = new[] { "Claude" }, enabled = true
            });
            Assert.Equal(HttpStatusCode.Created, legacy.StatusCode);

            var heartbeat = await client.PostAsJsonAsync("/api/fleet/heartbeat", new
            {
                machineId = "pc:Birch",
                capabilities = new object[]
                {
                    new { name = "claude", version = "2.1", status = "ok", available = true },
                    new { name = "codex", available = false, status = "missing" },
                    new { name = "agy", version = "0.4", available = true }
                },
                roles = new[] { "frontend" }
            });
            Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
            var reported = await heartbeat.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(3, reported.GetProperty("capabilities").GetArrayLength());

            var omitted = await client.PostAsJsonAsync("/api/fleet/heartbeat", new { machineId = "pc:Birch" });
            Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
            var kept = await omitted.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(3, kept.GetProperty("capabilities").GetArrayLength());

            using (var db = factory.CreateDbContext())
            {
                var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
                task.AssignedRole = "frontend";
                task.RequiredCapabilities = "[\"agy\"]";
                task.PreferredCli = "agy";
                db.SaveChanges();
            }

            var routing = await client.GetFromJsonAsync<JsonElement>($"/api/tasks/{taskId}/fleet-routing");
            Assert.Equal("frontend", routing.GetProperty("card").GetProperty("assignedRole").GetString());
            Assert.Contains(routing.GetProperty("machines").EnumerateArray(),
                m => m.GetProperty("machineId").GetString() == "pc:Birch" && m.GetProperty("eligible").GetBoolean());

            var activity = await client.GetFromJsonAsync<JsonElement>($"/api/tasks/{taskId}/fleet-activity");
            Assert.Equal(taskId, activity.GetProperty("taskId").GetInt32());
            Assert.True(activity.TryGetProperty("handoffs", out _));
            Assert.True(activity.TryGetProperty("pastLeases", out _));

            var live = await client.GetFromJsonAsync<JsonElement>("/api/fleet/live");
            Assert.Contains(live.GetProperty("machines").EnumerateArray(),
                m => m.GetProperty("machineId").GetString() == "pc:Birch"
                    && m.GetProperty("capabilities").GetArrayLength() == 3);

            var missing = await client.GetAsync("/api/tasks/99999/fleet-activity");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            await app.StopAsync();
            try { Directory.Delete(attachments, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task HeartbeatAuditsDurableRoutingChangesAndLeavesUnchangedTelemetryQuiet()
    {
        using var db = new SqliteTestFactory();
        var store = new FleetAssignmentStore(db);

        await store.HeartbeatAsync(new("pc:Birch", "Birch",
            [new("claude", "2.1.0", "ok", true)], ["backend"], "claude"));
        await store.HeartbeatAsync(new("pc:Birch", "Birch",
            [new("claude", "2.1.0", "ok", true)], ["backend"], "claude"));
        await store.HeartbeatAsync(new("pc:Birch"));
        await store.HeartbeatAsync(new("pc:Birch", Roles: ["qa"], PreferredCli: "codex"));

        using var context = db.CreateDbContext();
        var events = context.ActivityEvents
            .Where(e => e.EntityType == "FleetMachine" && e.EventType == "FleetMachineRoutingUpdated")
            .OrderBy(e => e.Id)
            .ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("pc:Birch", e.EntityKey));
        Assert.Contains("backend", events[0].AfterJson);
        Assert.Contains("qa", events[1].AfterJson);
        Assert.Contains("backend", events[1].BeforeJson);
        Assert.Contains("codex", events[1].AfterJson);
    }

    [Fact]
    public async Task ExplicitAssignmentRolesNarrowTheDefaultMachineWildcard()
    {
        Assert.Equal(["qa"], FleetRouting.MergeRoles(["any"], ["qa"]));
        Assert.Equal(["backend"], FleetRouting.MergeRoles(["backend"], ["any"]));
        Assert.Equal(["qa"], FleetRouting.MergeRoles(["backend", "qa"], ["qa"]));
        Assert.Empty(FleetRouting.MergeRoles(["backend"], ["qa"]));

        var backendCard = new FleetCardRouting(1, 51, "backend", [], null);
        var narrowed = FleetRouting.Evaluate("pc:Birch", [], ["any"], ["qa"], null, backendCard);
        Assert.False(narrowed.Eligible);
        Assert.Equal(["qa"], narrowed.Roles);

        using var db = new SqliteTestFactory();
        int taskId;
        using (var context = db.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            var task = new TaskItem { Name = "Needs backend", Feature = feature, AssignedRole = "backend" };
            context.Tasks.Add(task);
            context.SaveChanges();
            taskId = task.Id;
        }

        var assignments = new FleetAssignmentStore(db);
        await assignments.HeartbeatAsync(new("pc:Birch", "Birch"));
        await assignments.UpsertAsync(new("pc:Birch", 51, 1, 0, ["Claude"], true, ["qa"]));
        var routing = new FleetRoutingService(db, assignments);
        var snapshot = await routing.EvaluateCardAsync(taskId);
        Assert.False(Assert.Single(snapshot.Machines).Eligible);
        Assert.Empty(await routing.FilterAssignmentsAsync(51, null, "backend", null));
        Assert.Single(await routing.FilterAssignmentsAsync(51, null, "qa", null));

        var leases = new FleetLeaseStore(db, TimeProvider.System, assignments);
        var refused = await Assert.ThrowsAsync<ValidationException>(() =>
            leases.AcquireAsync(taskId, new("pc:Birch", "claude-1", "Claude", 30)));
        Assert.Contains("qa", refused.Message);
    }

    [Fact]
    public async Task FailedExpiryDeletionDoesNotLeavePhantomLeaseHistory()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-26T00:00:00Z"));
        var interceptor = new RenewLeaseOnExpiryDeleteInterceptor();
        using var db = new SqliteFileTestFactory(interceptor);
        int taskId;
        using (var context = db.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            var task = new TaskItem { Name = "Expiry race", Feature = feature };
            context.Tasks.Add(task);
            context.SaveChanges();
            taskId = task.Id;
        }

        interceptor.TaskId = taskId;
        interceptor.RenewedUntil = clock.Now.UtcDateTime.AddSeconds(45);
        var leases = new FleetLeaseStore(db, clock, new FleetAssignmentStore(db));
        await leases.AcquireAsync(taskId, new("pc:Birch", "claude-1", "Claude", 15));
        clock.Now = clock.Now.AddSeconds(16);

        // The interceptor renews the lease inside the expiry save, so the concurrency
        // token rolls that deletion back. Acquire then continues on the same context.
        var taken = await leases.AcquireAsync(taskId, new("pc:Cedar", "codex-1", "Codex", 30));
        Assert.Equal("pc:Cedar", taken.MachineId);
        Assert.Equal(1, interceptor.Renewals);

        var history = await leases.ListHistoryAsync(taskId);
        var expired = Assert.Single(history);
        Assert.Equal("expired", expired.EndReason);
        Assert.Equal("pc:Birch", expired.MachineId);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RenewLeaseOnExpiryDeleteInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public int TaskId { get; set; }
        public DateTime RenewedUntil { get; set; }
        public int Renewals { get; private set; }

        public override InterceptionResult<int> SavingChanges(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, InterceptionResult<int> result)
        {
            RenewIfExpiring(eventData);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await RenewIfExpiringAsync(eventData, cancellationToken);
            return result;
        }

        private void RenewIfExpiring(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData)
        {
            if (!ShouldRenew(eventData.Context)) return;
            Renewals++;
            eventData.Context!.Database.ExecuteSqlInterpolated(
                $"UPDATE FleetTaskLeases SET ExpiresAt = {RenewedUntil}, HeartbeatAt = {RenewedUntil} WHERE TaskId = {TaskId}");
        }

        private async Task RenewIfExpiringAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, CancellationToken ct)
        {
            if (!ShouldRenew(eventData.Context)) return;
            Renewals++;
            await eventData.Context!.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE FleetTaskLeases SET ExpiresAt = {RenewedUntil}, HeartbeatAt = {RenewedUntil} WHERE TaskId = {TaskId}",
                ct);
        }

        private bool ShouldRenew(Microsoft.EntityFrameworkCore.DbContext? context) =>
            Renewals == 0 && TaskId > 0 && context != null
            && context.ChangeTracker.Entries<FleetTaskLease>().Any(e => e.State == EntityState.Deleted)
            && context.ChangeTracker.Entries<FleetTaskLeaseHistory>().Any(e => e.State == EntityState.Added);
    }
}
