using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.Exports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class ProjectVelocityAndTimelineTests
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SchemaPatcher_EnsureEstimationAndVelocitySchema_IsIdempotentOnLegacyDb()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE "Projects" (
                    "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    "Name" TEXT NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL
                );
                CREATE TABLE "Features" (
                    "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    "ProjectId" INTEGER NOT NULL,
                    "Name" TEXT NOT NULL,
                    "SortOrder" INTEGER NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL
                );
                CREATE TABLE "Tasks" (
                    "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    "FeatureId" INTEGER NOT NULL,
                    "Name" TEXT NOT NULL,
                    "Status" INTEGER NOT NULL,
                    "Priority" INTEGER NOT NULL,
                    "SortOrder" INTEGER NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL
                );
                INSERT INTO Projects (Id, Name, CreatedAt, UpdatedAt)
                    VALUES (1, 'Legacy Project', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
                INSERT INTO Features (Id, ProjectId, Name, SortOrder, CreatedAt, UpdatedAt)
                    VALUES (1, 1, 'Phase 1', 1, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
                INSERT INTO Tasks (Id, FeatureId, Name, Status, Priority, SortOrder, CreatedAt, UpdatedAt)
                    VALUES (1, 1, 'Legacy Task', 0, 1, 1, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Act: run patcher twice to prove idempotency
        SchemaPatcher.EnsureEstimationAndVelocitySchema(conn);
        SchemaPatcher.EnsureEstimationAndVelocitySchema(conn);

        var taskCols = await GetColumnsAsync(conn, "Tasks");
        var projectCols = await GetColumnsAsync(conn, "Projects");

        Assert.Contains("StoryPoints", taskCols);
        Assert.Contains("TargetVelocityPointsPerDay", projectCols);
        Assert.Contains("IncludeWeekendsInForecast", projectCols);

        await using var probe = conn.CreateCommand();
        probe.CommandText = "SELECT Name FROM Tasks WHERE Id = 1";
        Assert.Equal("Legacy Task", (string?)await probe.ExecuteScalarAsync());
    }

    [Fact]
    public void Calculator_EnforcesMin3_AndRollsUpChildrenWithoutDoubleCounting()
    {
        var project = new Project { Id = 10, Name = "Estimation Engine" };
        var feature = new Feature { Id = 1, ProjectId = 10, Name = "Phase 1", SortOrder = 1 };

        var parent = new TaskItem
        {
            Id = 1,
            FeatureId = 1,
            Name = "Parent Milestone",
            StoryPoints = 8, // Must NOT double-count once children exist
            Status = WorkStatus.InProgress
        };
        var childA = new TaskItem
        {
            Id = 2,
            FeatureId = 1,
            ParentTaskId = 1,
            Name = "Child Leaf A",
            StoryPoints = 5,
            Status = WorkStatus.Done,
            CompletedAt = new DateTime(2026, 4, 6, 15, 0, 0, DateTimeKind.Utc)
        };
        var childB = new TaskItem
        {
            Id = 3,
            FeatureId = 1,
            ParentTaskId = 1,
            Name = "Child Leaf B",
            StoryPoints = null, // Defaults to baseline min 3
            Status = WorkStatus.Todo
        };
        var tinyStandalone = new TaskItem
        {
            Id = 4,
            FeatureId = 1,
            Name = "Tiny Leaf Clamped",
            StoryPoints = 1, // Enforced floor >= 3
            Status = WorkStatus.Todo
        };

        var snapshot = ProjectVelocityCalculator.Calculate(
            project,
            [feature],
            [parent, childA, childB, tinyStandalone],
            asOfDate: new DateOnly(2026, 4, 8));

        Assert.Equal(11, snapshot.TotalPoints); // 5 + 3 + 3 (parent not double-counted)
        Assert.Equal(5, snapshot.CompletedPoints);
        Assert.Equal(6, snapshot.RemainingPoints);

        var parentSummary = snapshot.ByTaskId[1];
        Assert.True(parentSummary.IsRolledUpFromChildren);
        Assert.Equal(8, parentSummary.EffectivePoints);
        Assert.Equal(5, parentSummary.EarnedPoints);

        var childBSummary = snapshot.ByTaskId[3];
        Assert.True(childBSummary.UsesDefaultBaseline);
        Assert.Equal(3, childBSummary.EffectivePoints);

        Assert.Equal(3, snapshot.ByTaskId[4].EffectivePoints);
    }

    [Fact]
    public void Calculator_HandlesCyclicParentTaskIdsSafely()
    {
        var project = new Project { Id = 11, Name = "Cycle Resilience" };
        var feature = new Feature { Id = 1, ProjectId = 11, Name = "Phase 1" };
        var a = new TaskItem { Id = 100, FeatureId = 1, ParentTaskId = 101, Name = "A", StoryPoints = 5 };
        var b = new TaskItem { Id = 101, FeatureId = 1, ParentTaskId = 100, Name = "B", StoryPoints = 3 };

        var snapshot = ProjectVelocityCalculator.Calculate(project, [feature], [a, b], new DateOnly(2026, 4, 8));

        Assert.True(snapshot.TotalPoints >= 0);
        Assert.Equal(2, snapshot.ByTaskId.Count);
    }

    [Fact]
    public void Calculator_ComputesMeasuredAndPlannedVelocity_WeekendToggle_AndSequentialPhases()
    {
        var project = new Project { Id = 12, Name = "Dynamic Delivery", IncludeWeekendsInForecast = false };
        var phase1 = new Feature { Id = 1, ProjectId = 12, Name = "Phase 1: Setup", SortOrder = 1 };
        var phase2 = new Feature { Id = 2, ProjectId = 12, Name = "Phase 2: Launch", SortOrder = 2 };

        // Fri Apr 3, 2026 as reference day; completions Mon Mar 30 (6 pts) & Wed Apr 1 (6 pts) -> 12 pts over Mon..Fri = 5 workdays = 2.4 pts/day
        var asOf = new DateOnly(2026, 4, 3);
        var tasks = new List<TaskItem>
        {
            new() { Id = 1, FeatureId = 1, Name = "Done 1", StoryPoints = 6, Status = WorkStatus.Done, CompletedAt = new DateTime(2026, 3, 30, 12, 0, 0, DateTimeKind.Utc) },
            new() { Id = 2, FeatureId = 1, Name = "Done 2", StoryPoints = 6, Status = WorkStatus.Done, CompletedAt = new DateTime(2026, 4, 1, 16, 0, 0, DateTimeKind.Utc) },
            new() { Id = 3, FeatureId = 1, Name = "Phase 1 Open", StoryPoints = 5, Status = WorkStatus.Todo },
            new() { Id = 4, FeatureId = 2, Name = "Phase 2 Open", StoryPoints = 5, Status = WorkStatus.Todo }
        };

        var measuredWeekday = ProjectVelocityCalculator.Calculate(project, [phase1, phase2], tasks, asOfDate: asOf);
        Assert.Equal("Measured", measuredWeekday.VelocitySource);
        Assert.NotNull(measuredWeekday.MeasuredPointsPerDay);
        Assert.True(measuredWeekday.MeasuredPointsPerDay > 0);
        Assert.Equal(22, measuredWeekday.TotalPoints);
        Assert.Equal(12, measuredWeekday.CompletedPoints);
        Assert.Equal(10, measuredWeekday.RemainingPoints);

        // With Planned velocity = 5 pts/day: 10 pts left = 2 workdays. From Fri Apr 3 skipping Sat/Sun (Apr 4-5) -> Tue Apr 7!
        project.TargetVelocityPointsPerDay = 5.0;
        var plannedWeekday = ProjectVelocityCalculator.Calculate(project, [phase1, phase2], tasks, asOfDate: asOf);
        Assert.Equal("Planned", plannedWeekday.VelocitySource);
        Assert.Equal(5.0, plannedWeekday.EffectivePointsPerDay);
        Assert.Equal(2, plannedWeekday.EstimatedWorkdaysRemaining);
        Assert.Equal(new DateOnly(2026, 4, 7), plannedWeekday.ProjectedCompletionDate);

        // Sequential Phase windows: Phase 1 takes workday 1 (Mon Apr 6), Phase 2 takes workday 2 (Tue Apr 7)
        Assert.Equal(2, plannedWeekday.PhaseTimelines.Count);
        Assert.True(plannedWeekday.PhaseTimelines[1].ProjectedEndDate >= plannedWeekday.PhaseTimelines[0].ProjectedEndDate);

        // Switch to 7-day schedule: 2 calendar days from Fri Apr 3 -> Sun Apr 5
        project.IncludeWeekendsInForecast = true;
        var plannedDaily = ProjectVelocityCalculator.Calculate(project, [phase1, phase2], tasks, asOfDate: asOf);
        Assert.Equal(new DateOnly(2026, 4, 5), plannedDaily.ProjectedCompletionDate);
    }

    [Fact]
    public void VelocitySvgRenderer_RendersForecastAndDailyCharts_AndEmptyFallback()
    {
        var emptyProject = new Project { Id = 1, Name = "Empty" };
        var emptySnapshot = ProjectVelocityCalculator.Calculate(emptyProject, [], [], new DateOnly(2026, 4, 8));
        var emptySvg = VelocitySvgRenderer.RenderForecastChartSvg(emptySnapshot);
        Assert.Contains("<svg", emptySvg, StringComparison.Ordinal);
        Assert.Contains("No tasks or story points", emptySvg, StringComparison.Ordinal);

        var activeProject = new Project { Id = 2, Name = "Active", TargetVelocityPointsPerDay = 8.0 };
        var feature = new Feature { Id = 1, ProjectId = 2, Name = "Phase 1" };
        var tasks = new List<TaskItem>
        {
            new() { Id = 1, FeatureId = 1, Name = "Done", StoryPoints = 5, Status = WorkStatus.Done, CompletedAt = new DateTime(2026, 4, 7, 12, 0, 0, DateTimeKind.Utc) },
            new() { Id = 2, FeatureId = 1, Name = "Todo", StoryPoints = 13, Status = WorkStatus.Todo }
        };
        var snapshot = ProjectVelocityCalculator.Calculate(activeProject, [feature], tasks, new DateOnly(2026, 4, 8));

        var forecastSvg = VelocitySvgRenderer.RenderForecastChartSvg(snapshot);
        var dailySvg = VelocitySvgRenderer.RenderDailyVelocityChartSvg(snapshot);

        Assert.Contains("<svg", forecastSvg, StringComparison.Ordinal);
        Assert.Contains("Actual Remaining", forecastSvg, StringComparison.Ordinal);
        Assert.Contains("Planned Forecast", forecastSvg, StringComparison.Ordinal);
        Assert.Contains("<svg", dailySvg, StringComparison.Ordinal);
        Assert.Contains("Daily Completed", dailySvg, StringComparison.Ordinal);
        Assert.Contains("Measured", dailySvg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestEndpoints_PreserveExplicitCompletedAtOnDoneTasks_AndRejectNonDone()
    {
        using var factory = new SqliteTestFactory();
        int projectId;
        int featureId;

        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "CompletedAt Migration Test" };
            var feature = new Feature { Name = "Phase 1", Project = project, SortOrder = 1 };
            db.AddRange(project, feature);
            await db.SaveChangesAsync();
            projectId = project.Id;
            featureId = feature.Id;
        }

        await using var host = await VelocityEndpointHost.StartAsync(factory);

        // Create a Done task with an explicit historical CompletedAt
        var day1Iso = "2026-12-01T14:30:00Z";
        int done1Id;
        using (var resp = await host.Client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "Done Day 1",
            status = "Done",
            storyPoints = 5,
            completedAt = day1Iso,
            actor = "Tester"
        }))
        {
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
            var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
            done1Id = json.GetProperty("id").GetInt32();
            var completedAtStr = json.GetProperty("completedAt").GetString()!;
            Assert.StartsWith("2026-12-01", completedAtStr, StringComparison.Ordinal);
        }

        // Reject CompletedAt when creating a non-Done task
        using (var badCreate = await host.Client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "Todo With CompletedAt",
            status = "Todo",
            completedAt = day1Iso
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badCreate.StatusCode);
        }

        // Create a Todo task then move to Done with a distinct historical date, plus update CompletedAt on an already-Done task
        int done2Id;
        using (var resp = await host.Client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
        {
            name = "Open Task",
            status = "Todo",
            storyPoints = 5
        }))
        {
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
            done2Id = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        }

        // Reject CompletedAt while still Todo
        using (var badPut = await host.Client.PutAsJsonAsync($"/api/tasks/{done2Id}", new
        {
            name = "Open Task",
            completedAt = "2026-12-03T12:00:00Z"
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badPut.StatusCode);
        }

        using (var goodPut = await host.Client.PutAsJsonAsync($"/api/tasks/{done2Id}", new
        {
            name = "Open Task",
            status = "Done",
            completedAt = "2026-12-03T12:00:00Z",
            actor = "Tester"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, goodPut.StatusCode);
            var json = await goodPut.Content.ReadFromJsonAsync<JsonElement>();
            Assert.StartsWith("2026-12-03", json.GetProperty("completedAt").GetString()!, StringComparison.Ordinal);
        }

        // Updating CompletedAt alone on an already-Done task is NOT treated as a no-op
        using (var backfillPut = await host.Client.PutAsJsonAsync($"/api/tasks/{done1Id}", new
        {
            name = "Done Day 1",
            completedAt = "2026-11-30T16:00:00Z",
            actor = "Tester"
        }))
        {
            var backfillBody = await backfillPut.Content.ReadAsStringAsync();
            Assert.True(backfillPut.StatusCode == HttpStatusCode.OK, $"Expected 200 OK on backfillPut, got {(int)backfillPut.StatusCode} ({backfillPut.StatusCode}): {backfillBody}");
            var json = JsonSerializer.Deserialize<JsonElement>(backfillBody, JsonOpts);
            Assert.StartsWith("2026-11-30", json.GetProperty("completedAt").GetString()!, StringComparison.Ordinal);
        }

        // Velocity calculation reflects the preserved multi-day history (Nov 30 + Dec 3) rather than collapsing into 1 day
        var velocity = await host.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/velocity");
        Assert.Equal(10, velocity.GetProperty("completedPoints").GetInt32());
        Assert.True(velocity.GetProperty("activeWorkdaysElapsed").GetInt32() > 1);
        var burndown = velocity.GetProperty("burndownHistory").EnumerateArray().ToList();
        Assert.Contains(burndown, e => e.GetProperty("date").GetString() == "2026-11-30" && e.GetProperty("completedOnDay").GetInt32() == 5);
        Assert.Contains(burndown, e => e.GetProperty("date").GetString() == "2026-12-03" && e.GetProperty("completedOnDay").GetInt32() == 5);
    }

    [Fact]
    public async Task RestEndpoints_ValidateMin3StoryPoints_AndPersistVelocitySettings()
    {
        using var factory = new SqliteTestFactory();
        int projectId;
        int featureId;
        int parentTaskId;

        using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "API Velocity Test" };
            var feature = new Feature { Name = "Phase 1", Project = project, SortOrder = 1 };
            var task = new TaskItem { Name = "Parent Task", Feature = feature, Status = WorkStatus.Todo };
            db.Add(task);
            await db.SaveChangesAsync();
            projectId = project.Id;
            featureId = feature.Id;
            parentTaskId = task.Id;
        }

        await using var host = await VelocityEndpointHost.StartAsync(factory);

        // Reject StoryPoints < 3 on child creation & task update
        using (var badCreate = await host.Client.PostAsJsonAsync(
            $"/api/tasks/{parentTaskId}/child-tasks",
            new { name = "Too small", storyPoints = 2, actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badCreate.StatusCode);
        }

        using (var goodChildResp = await host.Client.PostAsJsonAsync(
            $"/api/tasks/{parentTaskId}/child-tasks",
            new { name = "Sized subtask", storyPoints = 5, actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.Created, goodChildResp.StatusCode);
            var created = await goodChildResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            var childId = created.GetProperty("id").GetInt32();
            Assert.Equal(5, created.GetProperty("storyPoints").GetInt32());

            using var badUpdate = await host.Client.PutAsJsonAsync(
                $"/api/tasks/{childId}",
                new { name = "Sized subtask", storyPoints = 1, actor = "Tester" });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badUpdate.StatusCode);
            var badBody = await badUpdate.Content.ReadAsStringAsync();
            Assert.Contains("3", badBody, StringComparison.Ordinal);

            using var goodUpdate = await host.Client.PutAsJsonAsync(
                $"/api/tasks/{childId}",
                new { name = "Sized subtask", storyPoints = 8, actor = "Tester" });
            Assert.Equal(HttpStatusCode.OK, goodUpdate.StatusCode);
            var updatedJson = await goodUpdate.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            Assert.Equal(8, updatedJson.GetProperty("storyPoints").GetInt32());
        }

        // Verify PATCH /api/projects/{id}/velocity validates, persists, and clears
        using (var badPatch = await host.Client.PatchAsJsonAsync(
            $"/api/projects/{projectId}/velocity",
            new { targetVelocityPointsPerDay = -3.0, actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badPatch.StatusCode);
        }

        using (var patchResp = await host.Client.PatchAsJsonAsync(
            $"/api/projects/{projectId}/velocity",
            new { targetVelocityPointsPerDay = 9.5, includeWeekendsInForecast = true, actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);
            var snapshot = await patchResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            Assert.Equal(9.5, snapshot.GetProperty("effectivePointsPerDay").GetDouble());
            Assert.True(snapshot.GetProperty("includeWeekendsInForecast").GetBoolean());
            Assert.Equal(8, snapshot.GetProperty("totalPoints").GetInt32());
        }

        using (var getResp = await host.Client.GetAsync($"/api/projects/{projectId}/velocity"))
        {
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            var snapshot = await getResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            Assert.Equal("Planned", snapshot.GetProperty("velocitySource").GetString());
            Assert.Equal(9.5, snapshot.GetProperty("effectivePointsPerDay").GetDouble());
        }

        using (var clearResp = await host.Client.PatchAsJsonAsync(
            $"/api/projects/{projectId}/velocity",
            new { clearTargetVelocity = true, includeWeekendsInForecast = false, actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
            var snapshot = await clearResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            Assert.Equal("Baseline", snapshot.GetProperty("velocitySource").GetString());
            Assert.False(snapshot.GetProperty("includeWeekendsInForecast").GetBoolean());
        }

        // Verify activity audit captured StoryPoints update
        using var verifyDb = factory.CreateDbContext();
        var hasStoryPointsAudit = await verifyDb.ActivityEvents
            .AnyAsync(e => e.EventType == "TaskUpdated"
                && ((e.AfterJson ?? "").Contains("StoryPoints") || (e.Message ?? "").Contains("StoryPoints")));
        Assert.True(hasStoryPointsAudit);
        Assert.True(featureId > 0);
    }

    [Fact]
    public void ProjectPlanReportBuilder_IncludesDynamicStoryPointsAndSvgForecastWithoutProgressBars()
    {
        var project = new Project
        {
            Id = 99,
            Name = "Velocity Export Verification",
            Description = "Verify report shows story points, pace, and forecast SVG.",
            TargetVelocityPointsPerDay = 8.0
        };
        var f1 = new Feature { Id = 1, ProjectId = 99, Name = "Phase 1: Core Build", Description = "Foundations", SortOrder = 1 };
        f1.Tasks.Add(new TaskItem
        {
            Id = 10,
            FeatureId = 1,
            Name = "Done Item",
            Status = WorkStatus.Done,
            Priority = TaskPriority.High,
            StoryPoints = 5,
            CompletedAt = new DateTime(2026, 4, 7, 10, 0, 0, DateTimeKind.Utc)
        });
        f1.Tasks.Add(new TaskItem
        {
            Id = 11,
            FeatureId = 1,
            Name = "Remaining Item",
            Status = WorkStatus.Todo,
            Priority = TaskPriority.Medium,
            StoryPoints = 8
        });
        project.Features.Add(f1);

        var html = new ProjectPlanReportBuilder(new MarkdownRenderer()).BuildHtml(
            project,
            new ProjectPlanExportOptions { OrderMode = "completion", IncludeSystemMapping = false },
            generatedUtc: new DateTime(2026, 4, 8, 12, 0, 0, DateTimeKind.Utc));

        Assert.Contains("data-testid=\"report-velocity-forecast\"", html, StringComparison.Ordinal);
        Assert.Contains("<svg", html, StringComparison.Ordinal);
        Assert.Contains("5 / 13", html, StringComparison.Ordinal);
        Assert.Contains("8 pts/d", html, StringComparison.Ordinal);
        Assert.Contains("Delivery Velocity", html, StringComparison.Ordinal);
        Assert.DoesNotContain("kpi-bar", html, StringComparison.Ordinal);
        Assert.DoesNotContain("mini-bar", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<progress", html, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<List<string>> GetColumnsAsync(SqliteConnection conn, string table)
    {
        var cols = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{table}')";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            cols.Add(reader.GetString(1));
        }
        return cols;
    }

    private sealed class VelocityEndpointHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }

        private VelocityEndpointHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public static async Task<VelocityEndpointHost> StartAsync(SqliteTestFactory factory)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            using var shared = factory.CreateDbContext();
            var connection = shared.Database.GetDbConnection();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(connection));
            builder.Services.AddScoped<ITaskService>(sp => new TaskService(sp.GetRequiredService<IDbContextFactory<AppDbContext>>()));

            var app = builder.Build();
            try
            {
                app.MapProjectVelocityEndpoints();
                app.MapTaskEndpoints();
                await app.StartAsync();
                return new VelocityEndpointHost(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
