using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetAssignmentEndpointTests
{
    [Fact]
    public async Task AssignmentApiSupportsMultiProjectWritesValidationAndLiveReads()
    {
        using var factory = new SqliteFileTestFactory();
        using (var db = factory.CreateDbContext())
        {
            db.Projects.AddRange(
                new Project { Id = 51, Name = "Roadmap" },
                new Project { Id = 73, Name = "Portal" });
            db.SaveChanges();
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddSingleton<AzureVmDiscovery>();
        builder.Services.AddSingleton<FleetLiveComposer>();
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetProjectMemoryStore>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetLiveService>();
        builder.Services.AddScoped<FleetRoutingService>();
        await using var app = builder.Build();
        app.MapFleetEndpoints();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            var created = await client.PostAsJsonAsync("/api/fleet/assignments", new
            {
                machineId = "pc:Birch", projectId = 51, maxLanes = 2, priority = 4,
                providers = new[] { "Claude", "Codex" }, enabled = true
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var first = await created.Content.ReadFromJsonAsync<JsonElement>();
            var id = first.GetProperty("id").GetInt32();

            var second = await client.PutAsJsonAsync("/api/fleet/assignments", new
            {
                assignments = new[]
                {
                    new { machineId = "pc:Birch", projectId = 73, maxLanes = 1, priority = 1, providers = new[] { "Codex" }, enabled = true }
                }
            });
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);

            var listed = await client.GetFromJsonAsync<JsonElement>("/api/fleet/assignments?machineId=pc:Birch");
            Assert.Equal(2, listed.GetProperty("assignments").GetArrayLength());

            var invalidProject = await client.PostAsJsonAsync("/api/fleet/assignments",
                new { machineId = "pc:Birch", projectId = 99, maxLanes = 1 });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidProject.StatusCode);

            var emptyProviders = await client.PostAsJsonAsync("/api/fleet/assignments",
                new { machineId = "pc:Cedar", projectId = 51, maxLanes = 1, providers = Array.Empty<string>() });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, emptyProviders.StatusCode);

            var partialBulk = await client.PutAsJsonAsync("/api/fleet/assignments", new
            {
                assignments = new object[]
                {
                    new { machineId = "pc:Cedar", projectId = 51, maxLanes = 1, providers = new[] { "Claude" }, enabled = true },
                    new { machineId = "pc:Cedar", projectId = 99, maxLanes = 1 }
                }
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, partialBulk.StatusCode);
            var afterPartial = await client.GetFromJsonAsync<JsonElement>("/api/fleet/assignments?machineId=pc:Cedar");
            Assert.Equal(0, afterPartial.GetProperty("assignments").GetArrayLength());

            var negative = await client.PostAsJsonAsync("/api/fleet/assignments",
                new { machineId = "pc:Cedar", projectId = 51, maxLanes = -1 });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, negative.StatusCode);

            var updated = await client.PutAsJsonAsync($"/api/fleet/assignments/{id}",
                new { projectId = 51, maxLanes = 3, priority = 8, enabled = false });
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            var updatedBody = await updated.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(3, updatedBody.GetProperty("maxLanes").GetInt32());
            Assert.False(updatedBody.GetProperty("enabled").GetBoolean());

            var machinePut = await client.PutAsJsonAsync("/api/fleet/machines/pc:Birch/assignments", new
            {
                assignments = new[]
                {
                    new { projectId = 51, maxLanes = 2, priority = 5, providers = new[] { "Claude" }, enabled = true },
                    new { projectId = 73, maxLanes = 1, priority = 2, providers = new[] { "Codex" }, enabled = true }
                }
            });
            Assert.Equal(HttpStatusCode.OK, machinePut.StatusCode);
            var machineBody = await machinePut.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2, machineBody.GetProperty("assignments").GetArrayLength());

            var live = await client.GetFromJsonAsync<JsonElement>("/api/fleet/live");
            Assert.True(live.TryGetProperty("machines", out var machines));
            Assert.Contains(machines.EnumerateArray(), m => m.GetProperty("machineId").GetString() == "pc:Birch"
                && m.GetProperty("assignments").GetArrayLength() == 2);

            var missing = await client.GetAsync("/api/fleet/assignments/9999");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            var current = await client.GetFromJsonAsync<JsonElement>("/api/fleet/assignments?machineId=pc:Birch");
            var currentId = current.GetProperty("assignments")[0].GetProperty("id").GetInt32();
            var deleted = await client.DeleteAsync($"/api/fleet/assignments/{currentId}");
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
