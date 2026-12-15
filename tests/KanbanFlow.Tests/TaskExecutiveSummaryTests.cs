using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;

namespace KanbanFlow.Tests;

public sealed class TaskExecutiveSummaryTests
{
    [Fact]
    public void EnsureTaskExecutiveSummaryColumn_AddsColumnToLegacyTableAndIsIdempotent()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE Tasks (
                    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    FeatureId INTEGER NOT NULL,
                    Name TEXT NOT NULL,
                    Description TEXT NULL,
                    Status INTEGER NOT NULL,
                    Priority INTEGER NOT NULL,
                    SortOrder REAL NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                """;
            create.ExecuteNonQuery();
        }

        Assert.False(HasColumn(connection, "Tasks", "ExecutiveSummary"));

        SchemaPatcher.EnsureTaskExecutiveSummaryColumn(connection);
        Assert.True(HasColumn(connection, "Tasks", "ExecutiveSummary"));

        // Second call must be a clean no-op.
        SchemaPatcher.EnsureTaskExecutiveSummaryColumn(connection);
        Assert.True(HasColumn(connection, "Tasks", "ExecutiveSummary"));
    }

    [Fact]
    public async Task TaskService_CreatesUpdatesClearsValidationAndAuditsExecutiveSummary()
    {
        using var factory = new SqliteTestFactory();
        int featureId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Exec Summary Project" };
            var feature = new Feature { Project = project, Name = "Phase 1" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            featureId = feature.Id;
        }

        var svc = new TaskService(factory);

        // Create with whitespace padded summary -> trimmed cleanly.
        var created = await svc.CreateAsync(new TaskCreate(
            FeatureId: featureId,
            Name: "Prepare Launch Checklist",
            Description: "### Technical Details & Workflow\nRun `./verify.ps1` on `10.0.1.50`.",
            ExecutiveSummary: "  Confirms all public website readiness checks pass before launch.  "), actor: "Joel Fuller");

        Assert.Equal("Confirms all public website readiness checks pass before launch.", created.ExecutiveSummary);

        // Over max length rejected cleanly on create and update.
        var tooLong = new string('x', TaskService.MaxExecutiveSummaryLength + 1);
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.CreateAsync(new TaskCreate(featureId, "Too Long", ExecutiveSummary: tooLong), actor: "Joel Fuller"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            svc.UpdateAsync(created.Id, new TaskUpdate(ExecutiveSummary: tooLong), actor: "Joel Fuller"));

        // Idempotent no-op when updated with identical trimmed summary.
        await svc.UpdateAsync(created.Id, new TaskUpdate(
            ExecutiveSummary: "Confirms all public website readiness checks pass before launch."), actor: "Joel Fuller");
        await using (var db = factory.CreateDbContext())
        {
            Assert.DoesNotContain(
                await db.ActivityEvents.Where(e => e.EntityId == created.Id).ToListAsync(),
                e => e.EventType == "TaskUpdated");
        }

        // Update with new summary -> audited in TaskUpdated snapshot.
        var updated = await svc.UpdateAsync(created.Id, new TaskUpdate(
            ExecutiveSummary: "Validates public launch sign-off across teams."), actor: "Joel Fuller");
        Assert.Equal("Validates public launch sign-off across teams.", updated.ExecutiveSummary);

        await using (var db = factory.CreateDbContext())
        {
            var updateEvent = await db.ActivityEvents
                .Where(e => e.EntityId == created.Id && e.EventType == "TaskUpdated")
                .SingleAsync();
            Assert.Contains("ExecutiveSummary", updateEvent.Message, StringComparison.Ordinal);
            Assert.Contains("Confirms all public website readiness checks pass before launch.", updateEvent.BeforeJson, StringComparison.Ordinal);
            Assert.Contains("Validates public launch sign-off across teams.", updateEvent.AfterJson, StringComparison.Ordinal);
        }

        // Clear via ClearExecutiveSummary flag.
        var clearedFlag = await svc.UpdateAsync(created.Id, new TaskUpdate(ClearExecutiveSummary: true), actor: "Joel Fuller");
        Assert.Null(clearedFlag.ExecutiveSummary);

        // Re-set then clear via empty/whitespace string (UI/MCP convention).
        await svc.UpdateAsync(created.Id, new TaskUpdate(ExecutiveSummary: "Temporary summary"), actor: "Joel Fuller");
        var clearedBlank = await svc.UpdateAsync(created.Id, new TaskUpdate(ExecutiveSummary: "   "), actor: "Joel Fuller");
        Assert.Null(clearedBlank.ExecutiveSummary);
    }

    [Fact]
    public async Task RestAndMcp_RoundTripExecutiveSummary_SetUpdateClearAndValidate()
    {
        using var factory = new SqliteTestFactory();
        int projectId, featureId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "REST/MCP Exec Summary" };
            var feature = new Feature { Project = project, Name = "Phase 1" };
            db.Features.Add(feature);
            await db.SaveChangesAsync();
            projectId = project.Id;
            featureId = feature.Id;
        }

        await using var host = await TaskDeleteActorEndpointTests.TaskHost.StartAsync(factory);

        // POST /api/features/{id}/tasks
        using var createRes = await host.Client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "REST Task",
            description = "Technical setup `sqlmi-prod`",
            executiveSummary = "  Plain summary from REST API. ",
            actor = "Joel Fuller"
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createdJson = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var taskId = createdJson.RootElement.GetProperty("id").GetInt32();
        Assert.Equal("Plain summary from REST API.", createdJson.RootElement.GetProperty("executiveSummary").GetString());

        // POST /api/tasks/{parentTaskId}/child-tasks
        using var childRes = await host.Client.PostAsJsonAsync($"/api/tasks/{taskId}/child-tasks", new
        {
            name = "Child Step",
            executiveSummary = "Plain child step summary.",
            actor = "Joel Fuller"
        });
        Assert.Equal(HttpStatusCode.Created, childRes.StatusCode);
        using var childJson = JsonDocument.Parse(await childRes.Content.ReadAsStringAsync());
        Assert.Equal("Plain child step summary.", childJson.RootElement.GetProperty("executiveSummary").GetString());

        // GET /api/tasks/{id}, /api/projects/{id}/tasks, /api/tasks/{id}/context
        using var getTaskJson = JsonDocument.Parse(await host.Client.GetStringAsync($"/api/tasks/{taskId}"));
        Assert.Equal("Plain summary from REST API.", getTaskJson.RootElement.GetProperty("executiveSummary").GetString());

        using var listTasksJson = JsonDocument.Parse(await host.Client.GetStringAsync($"/api/projects/{projectId}/tasks"));
        Assert.Contains(listTasksJson.RootElement.EnumerateArray(),
            el => el.GetProperty("id").GetInt32() == taskId
               && el.GetProperty("executiveSummary").GetString() == "Plain summary from REST API.");

        using var stepContextJson = JsonDocument.Parse(await host.Client.GetStringAsync($"/api/tasks/{taskId}/context"));
        Assert.Equal("Plain summary from REST API.",
            stepContextJson.RootElement.GetProperty("task").GetProperty("executiveSummary").GetString());

        // PUT update & validation 422
        var overLimit = new string('z', TaskService.MaxExecutiveSummaryLength + 1);
        using var tooLongRes = await host.Client.PutAsJsonAsync($"/api/tasks/{taskId}", new
        {
            name = "REST Task",
            executiveSummary = overLimit,
            actor = "Joel Fuller"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLongRes.StatusCode);

        using var clearRes = await host.Client.PutAsJsonAsync($"/api/tasks/{taskId}", new
        {
            name = "REST Task",
            clearExecutiveSummary = true,
            actor = "Joel Fuller"
        });
        Assert.Equal(HttpStatusCode.OK, clearRes.StatusCode);
        using var clearedJson = JsonDocument.Parse(await clearRes.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, clearedJson.RootElement.GetProperty("executiveSummary").ValueKind);

        // Native MCP round-trip
        var svc = new TaskService(factory);
        var mcpCreated = await KanbanMcpTools.CreateTask(
            svc, featureId, "MCP Task",
            description: "Technical commands",
            executiveSummary: "MCP plain-English summary.",
            actor: "Joel Fuller");
        Assert.Equal("MCP plain-English summary.", mcpCreated.ExecutiveSummary);

        var mcpDetail = await KanbanMcpTools.GetTask(factory, mcpCreated.Id);
        Assert.Equal("MCP plain-English summary.", mcpDetail.ExecutiveSummary);

        var ctx = await KanbanMcpTools.GetProjectContext(factory, projectId);
        Assert.Contains(ctx.Tasks, t => t.Id == mcpCreated.Id && t.ExecutiveSummary == "MCP plain-English summary.");

        var mcpUpdated = await KanbanMcpTools.UpdateTask(
            svc, mcpCreated.Id, new TaskUpdate(ExecutiveSummary: "Updated via MCP."), actor: "Joel Fuller");
        Assert.Equal("Updated via MCP.", mcpUpdated.ExecutiveSummary);
    }

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{table}')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
