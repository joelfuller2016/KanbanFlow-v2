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
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetHandoffChainTests
{
    [Fact]
    public async Task BuildReviewQaDeployFixtureReturnsOldestFirstRolesAndOutcomes()
    {
        using var env = await ChainHost.StartAsync();
        var taskId = env.TaskId;

        await env.HoldAsync("pc:Desk", "claude-build", "Claude");
        await env.PhaseAsync(taskId, "pc:Desk", "claude-build", "working");
        await env.PhaseAsync(taskId, "pc:Desk", "claude-build", "pr-opened");
        await env.PacketAsync(taskId, "pc:Desk", "claude-build", "Claude", "build");
        await env.ReleaseAsync(taskId, "pc:Desk", "claude-build");

        await env.HoldAsync("pc:Desk", "codex-review", "Codex");
        await env.PhaseAsync(taskId, "pc:Desk", "codex-review", "review");
        await env.PacketAsync(taskId, "pc:Desk", "codex-review", "Codex", "review");
        await env.ReleaseAsync(taskId, "pc:Desk", "codex-review");

        await env.HoldAsync("pc:Desk", "qa-1", "GSD");
        await env.PhaseAsync(taskId, "pc:Desk", "qa-1", "qa");
        await env.PacketAsync(taskId, "pc:Desk", "qa-1", "GSD", "qa", outcome: "passed");
        await env.ReleaseAsync(taskId, "pc:Desk", "qa-1");

        await env.HoldAsync("pc:Desk", "deploy-1", "Codex");
        await env.PhaseAsync(taskId, "pc:Desk", "deploy-1", "deploy");

        var chain = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{taskId}/handoff-chain");
        Assert.Equal(4, chain.GetArrayLength());
        Assert.Equal(new[] { "build", "review", "qa", "deploy" },
            chain.EnumerateArray().Select(e => e.GetProperty("role").GetString()!).ToArray());
        Assert.Equal(new[] { "pr-opened", "reviewed", "qa-passed", "in-progress" },
            chain.EnumerateArray().Select(e => e.GetProperty("outcome").GetString()!).ToArray());
        Assert.Equal("Claude", chain[0].GetProperty("actor").GetString());
        Assert.Equal("codex-review", chain[1].GetProperty("laneId").GetString());
        Assert.False(chain[3].TryGetProperty("endedAt", out var ended) && ended.ValueKind != JsonValueKind.Null);
        Assert.True(chain[0].GetProperty("durationSeconds").GetInt64() >= 0);
        Assert.True(chain[0].GetProperty("startedAt").GetDateTime() <= chain[1].GetProperty("startedAt").GetDateTime());
    }

    [Fact]
    public async Task ExpiredLeaseMidChainIsMarkedExpiredThenTheNextHolderContinues()
    {
        using var env = await ChainHost.StartAsync();
        var taskId = env.TaskId;

        await env.HoldAsync("pc:Desk", "claude-build", "Claude");
        await env.PacketAsync(taskId, "pc:Desk", "claude-build", "Claude", "build");
        await env.ExpireActiveLeaseAsync(taskId);

        await env.HoldAsync("pc:Desk", "codex-review", "Codex");
        await env.PhaseAsync(taskId, "pc:Desk", "codex-review", "review");

        var chain = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{taskId}/handoff-chain");
        Assert.Equal(2, chain.GetArrayLength());
        Assert.Equal("expired", chain[0].GetProperty("outcome").GetString());
        Assert.Equal("build", chain[0].GetProperty("role").GetString());
        Assert.Equal("in-progress", chain[1].GetProperty("outcome").GetString());
        Assert.Equal("review", chain[1].GetProperty("role").GetString());
        Assert.Equal("claude-build", chain[0].GetProperty("laneId").GetString());
        Assert.Equal("codex-review", chain[1].GetProperty("laneId").GetString());
    }

    [Fact]
    public async Task CardWithNoFleetHistoryReturnsEmptyArray()
    {
        using var env = await ChainHost.StartAsync();
        var response = await env.Client.GetAsync($"/api/tasks/{env.TaskId}/handoff-chain");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var chain = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, chain.ValueKind);
        Assert.Equal(0, chain.GetArrayLength());
    }

    [Fact]
    public async Task UnknownTaskReturns404()
    {
        using var env = await ChainHost.StartAsync();
        var response = await env.Client.GetAsync("/api/tasks/999999/handoff-chain");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task LegacyLeaseWithoutStageFallsBackToAssignmentLaneRole()
    {
        using var env = await ChainHost.StartAsync(assignmentRoles: ["qa"]);
        await env.HoldAsync("pc:Desk", "qa-legacy", "Claude");
        await env.ReleaseAsync(env.TaskId, "pc:Desk", "qa-legacy");

        var chain = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{env.TaskId}/handoff-chain");
        var row = Assert.Single(chain.EnumerateArray());
        Assert.Equal("qa", row.GetProperty("role").GetString());
        Assert.Equal("released", row.GetProperty("outcome").GetString());
        Assert.Equal("qa-legacy", row.GetProperty("laneId").GetString());
        Assert.Equal("pc:Desk", row.GetProperty("machineId").GetString());
    }

    [Fact]
    public async Task QaPhaseWithoutVerdictIsNotReportedAsPassed()
    {
        using var env = await ChainHost.StartAsync(assignmentRoles: ["qa"]);
        await env.HoldAsync("pc:Desk", "qa-1", "GSD");
        await env.PhaseAsync(env.TaskId, "pc:Desk", "qa-1", "qa");
        await env.ReleaseAsync(env.TaskId, "pc:Desk", "qa-1");

        var chain = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{env.TaskId}/handoff-chain");
        var row = Assert.Single(chain.EnumerateArray());
        Assert.Equal("qa", row.GetProperty("role").GetString());
        Assert.Equal("released", row.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task RecordedQaVerdictsSetPassedAndFailedOutcomes()
    {
        using var env = await ChainHost.StartAsync(assignmentRoles: ["qa"]);
        await env.HoldAsync("pc:Desk", "qa-1", "GSD");
        await env.PhaseAsync(env.TaskId, "pc:Desk", "qa-1", "qa");
        env.RecordQaEvent(env.TaskId, passed: false);
        await env.ReleaseAsync(env.TaskId, "pc:Desk", "qa-1");

        var failed = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{env.TaskId}/handoff-chain");
        Assert.Equal("qa-failed", Assert.Single(failed.EnumerateArray()).GetProperty("outcome").GetString());

        await env.HoldAsync("pc:Desk", "qa-1", "GSD");
        env.RecordQaEvent(env.TaskId, passed: true);
        await env.ReleaseAsync(env.TaskId, "pc:Desk", "qa-1");

        var chain = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{env.TaskId}/handoff-chain");
        Assert.Equal(2, chain.GetArrayLength());
        Assert.Equal("qa-failed", chain[0].GetProperty("outcome").GetString());
        Assert.Equal("qa-passed", chain[1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task HandoffFromAnotherLaneOnTheSameMachineIsNotConsumed()
    {
        using var env = await ChainHost.StartAsync();
        await env.HoldAsync("pc:Desk", "claude-build", "Claude");
        await env.PacketAsync(env.TaskId, "pc:Desk", "codex-review", "Codex", "review");
        await env.ReleaseAsync(env.TaskId, "pc:Desk", "claude-build");

        var chain = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{env.TaskId}/handoff-chain");
        Assert.Equal(2, chain.GetArrayLength());
        Assert.Equal("claude-build", chain[0].GetProperty("laneId").GetString());
        Assert.Equal("build", chain[0].GetProperty("role").GetString());
        Assert.Equal("released", chain[0].GetProperty("outcome").GetString());
        Assert.Equal("codex-review", chain[1].GetProperty("laneId").GetString());
        Assert.Equal("review", chain[1].GetProperty("role").GetString());
        Assert.Equal("reviewed", chain[1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task PassingQaMessageThatMentionsFailedIsStillPassed()
    {
        using var env = await ChainHost.StartAsync(assignmentRoles: ["qa"]);
        await env.HoldAsync("pc:Desk", "qa-1", "GSD");
        env.RecordQaEvent(env.TaskId, passed: true, message: "0 failed, QA passed");
        await env.ReleaseAsync(env.TaskId, "pc:Desk", "qa-1");

        var chain = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{env.TaskId}/handoff-chain");
        var row = Assert.Single(chain.EnumerateArray());
        Assert.Equal("qa", row.GetProperty("role").GetString());
        Assert.Equal("qa-passed", row.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task RoleNeutralPhaseKeepsQaAssignmentFallback()
    {
        using var env = await ChainHost.StartAsync(assignmentRoles: ["qa"]);
        await env.HoldAsync("pc:Desk", "qa-1", "GSD");
        await env.PhaseAsync(env.TaskId, "pc:Desk", "qa-1", "working");

        var chain = await env.Client.GetFromJsonAsync<JsonElement>($"/api/tasks/{env.TaskId}/handoff-chain");
        var row = Assert.Single(chain.EnumerateArray());
        Assert.Equal("qa", row.GetProperty("role").GetString());
        Assert.Equal("in-progress", row.GetProperty("outcome").GetString());
    }

    private sealed class ChainHost : IDisposable
    {
        public required HttpClient Client { get; init; }
        public required WebApplication App { get; init; }
        public required SqliteFileTestFactory Factory { get; init; }
        public required int TaskId { get; init; }
        public required string Attachments { get; init; }
        public required FleetLeaseStore Leases { get; init; }
        public required FleetHandoffStore Handoffs { get; init; }
        public required FleetPhaseEventStore Phases { get; init; }

        public static async Task<ChainHost> StartAsync(IReadOnlyList<string>? assignmentRoles = null)
        {
            var factory = new SqliteFileTestFactory();
            int taskId;
            using (var db = factory.CreateDbContext())
            {
                SchemaPatcher.EnsureFleetCoordinationTables(db);
                SchemaPatcher.EnsureFleetPhase3Schema(db);
                FleetPhaseEventSchema.EnsureSchema(db);
                FleetHandoffPipelineSchema.EnsureSchema(db);
                var feature = new Feature { Name = "Work", Project = new Project { Name = "Chain" } };
                var task = new TaskItem { Name = "Handoff chain", Feature = feature };
                db.Tasks.Add(task);
                db.SaveChanges();
                taskId = task.Id;
            }

            var assignments = new FleetAssignmentStore(factory);
            await assignments.HeartbeatAsync(new("pc:Desk", "Desk", Roles: assignmentRoles ?? ["any"]));
            int projectId;
            using (var db = factory.CreateDbContext())
                projectId = db.Tasks.Where(t => t.Id == taskId).Select(t => t.Feature.ProjectId).Single();
            await assignments.UpsertAsync(new("pc:Desk", projectId, 4, 1, ["Claude", "Codex"], true, assignmentRoles));

            var attachments = Path.Combine(Path.GetTempPath(), $"kf-handoff-chain-{Guid.NewGuid():N}");
            Directory.CreateDirectory(attachments);
            var leases = new FleetLeaseStore(factory, TimeProvider.System, assignments);
            var handoffs = new FleetHandoffStore(factory,
                new TaskResourceService(factory, new TaskAttachmentStorage(attachments)), new TaskService(factory));
            var phases = new FleetPhaseEventStore(factory, TimeProvider.System);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(new TaskAttachmentStorage(attachments));
            builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
            builder.Services.AddScoped<ITaskService>(_ => new TaskService(factory));
            builder.Services.AddScoped<FleetAssignmentStore>();
            builder.Services.AddScoped<FleetHandoffStore>();
            builder.Services.AddScoped<FleetLeaseStore>();
            builder.Services.AddScoped<FleetRoutingService>();
            builder.Services.AddScoped<FleetCardActivityStore>();
            builder.Services.AddScoped<FleetHandoffChain>();
            var app = builder.Build();
            app.MapFleetHandoffEndpoints();
            await app.StartAsync();

            return new ChainHost
            {
                Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) },
                App = app,
                Factory = factory,
                TaskId = taskId,
                Attachments = attachments,
                Leases = leases,
                Handoffs = handoffs,
                Phases = phases
            };
        }

        public Task HoldAsync(string machineId, string laneId, string provider) =>
            Leases.AcquireAsync(TaskId, new(machineId, laneId, provider, 120));

        public Task ReleaseAsync(int taskId, string machineId, string laneId) =>
            Leases.ReleaseAsync(taskId, new(machineId, laneId));

        public async Task PacketAsync(int taskId, string machineId, string laneId, string provider, string stage, string? outcome = null)
        {
            await Handoffs.CreateAsync(taskId, new(
                machineId, laneId, provider, $"Finished {stage}.", "Next stage",
                $"cursor/card-{taskId}", "https://github.com/joelfuller2016/KanbanFlow-v2/pull/718",
                null, "handoff", $"/tmp/wt-{taskId}", "dotnet test: passed", "Next", "None", "Open the PR",
                Stage: stage, Outcome: outcome, Packet: true));
        }

        public async Task PhaseAsync(int taskId, string machineId, string laneId, string phase)
        {
            var lease = await Leases.GetAsync(taskId);
            await Phases.RecordAsync(taskId, new(machineId, laneId, phase, LeaseId: lease!.Id));
        }

        public async Task ExpireActiveLeaseAsync(int taskId)
        {
            using var db = Factory.CreateDbContext();
            var lease = db.FleetTaskLeases.Single(l => l.TaskId == taskId);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            db.SaveChanges();
            await Leases.GetAsync(taskId);
        }

        public void RecordQaEvent(int taskId, bool passed, string? message = null)
        {
            using var db = Factory.CreateDbContext();
            db.FleetCardEvents.Add(new FleetCardEvent
            {
                TaskId = taskId,
                Kind = FleetCardEventKinds.Qa,
                Actor = "qa-1",
                Message = message ?? (passed ? "QA passed on TEST." : "QA failed on TEST."),
                Detail = passed ? "pass" : "fail",
                CreatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        public void Dispose()
        {
            Client.Dispose();
            App.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Factory.Dispose();
            try { Directory.Delete(Attachments, true); } catch (IOException) { }
        }
    }
}
