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

public sealed class FleetCoordinationEndpointTests
{
    [Fact]
    public async Task MemoryHandoffAndLeaseRoutesCoverTheFleetContract()
    {
        using var factory = new SqliteFileTestFactory();
        int taskId;
        using (var db = factory.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            var task = new TaskItem { Name = "Coordinate lanes", Feature = feature };
            db.Tasks.Add(task);
            db.SaveChanges();
            taskId = task.Id;
        }

        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-api-{Guid.NewGuid():N}");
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

            var created = await client.PostAsJsonAsync("/api/projects/51/memory", new
            {
                title = "Build command",
                content = "Run dotnet test",
                agentName = "claude-1",
                provider = "Claude",
                tags = "build"
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var note = await created.Content.ReadFromJsonAsync<JsonElement>();
            var noteId = note.GetProperty("id").GetInt32();

            var listed = await client.GetFromJsonAsync<JsonElement>("/api/projects/51/memory");
            Assert.Equal(1, listed.GetProperty("notes").GetArrayLength());

            var missingProject = await client.GetAsync("/api/projects/999/memory");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, missingProject.StatusCode);

            var missingCard = await client.PostAsJsonAsync("/api/projects/51/memory", new
            {
                title = "Missing card",
                content = "This note points at a deleted card.",
                agentName = "claude-1",
                taskId = 99999
            });
            Assert.Equal(HttpStatusCode.NotFound, missingCard.StatusCode);
            var missingCardBody = await missingCard.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains("99999", missingCardBody.GetProperty("message").GetString());

            var handoff = await client.PostAsJsonAsync($"/api/tasks/{taskId}/handoffs", new
            {
                machineId = "pc:Birch",
                agentName = "claude-1",
                provider = "Claude",
                summary = "Memory API works.",
                nextStep = "Codex should take the lease.",
                branch = "cursor/fleet-shared-memory-leases-7868",
                prUrl = "https://github.com/joelfuller2016/KanbanFlow-v2/pull/703",
                issueUrl = "https://github.com/joelfuller2016/KanbanFlow-v2/issues/700",
                status = "handoff"
            });
            Assert.Equal(HttpStatusCode.Created, handoff.StatusCode);
            var handoffs = await client.GetFromJsonAsync<JsonElement>($"/api/tasks/{taskId}/handoffs");
            Assert.Equal(1, handoffs.GetProperty("handoffs").GetArrayLength());

            using (var db = factory.CreateDbContext())
            {
                Assert.Contains(db.TaskAttachments, a => a.TaskItemId == taskId && a.SourceUrl.Contains("/pull/703"));
            }

            var lease = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease", new
            {
                machineId = "pc:Birch", laneId = "claude-1", provider = "Claude", ttlSeconds = 30
            });
            Assert.Equal(HttpStatusCode.OK, lease.StatusCode);

            var conflict = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease", new
            {
                machineId = "pc:Cedar", laneId = "codex-1", provider = "Codex", ttlSeconds = 30
            });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            var conflictBody = await conflict.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("pc:Birch", conflictBody.GetProperty("holder").GetProperty("machineId").GetString());

            var heartbeat = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease/heartbeat", new
            {
                machineId = "pc:Birch", laneId = "claude-1"
            });
            Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);

            var live = await client.GetFromJsonAsync<JsonElement>("/api/fleet/live");
            Assert.Contains(live.GetProperty("machines").EnumerateArray(),
                m => m.GetProperty("machineId").GetString() == "pc:Birch"
                    && m.GetProperty("activeLeases").GetArrayLength() == 1);

            var rateLimited = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease/heartbeat", new
            {
                machineId = "pc:Birch", laneId = "claude-1", rateLimited = true
            });
            Assert.Equal(HttpStatusCode.OK, rateLimited.StatusCode);
            var released = await rateLimited.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(released.GetProperty("released").GetBoolean());

            var takeover = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease", new
            {
                machineId = "pc:Cedar", laneId = "codex-1", provider = "Codex", ttlSeconds = 30
            });
            Assert.Equal(HttpStatusCode.OK, takeover.StatusCode);

            var deletedLease = await client.DeleteAsync($"/api/tasks/{taskId}/lease?machineId=pc:Cedar&laneId=codex-1");
            Assert.Equal(HttpStatusCode.NoContent, deletedLease.StatusCode);

            var deletedNote = await client.DeleteAsync($"/api/projects/51/memory/{noteId}?actor=claude-1");
            Assert.Equal(HttpStatusCode.NoContent, deletedNote.StatusCode);
        }
        finally
        {
            await app.StopAsync();
            try { Directory.Delete(attachments, true); } catch (IOException) { }
        }
    }
}
