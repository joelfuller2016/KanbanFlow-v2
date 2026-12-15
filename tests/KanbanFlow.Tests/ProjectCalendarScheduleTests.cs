using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class ProjectCalendarScheduleTests
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Fact]
    public void UsHolidayCalendar_ComputesAll11FederalHolidays_AndObservedShifts()
    {
        var holidays2026 = UsHolidayCalendar.GetHolidaysForYear(2026);
        Assert.Contains(holidays2026, h => h.Name == "New Year's Day" && h.Date == new DateOnly(2026, 1, 1));
        Assert.Contains(holidays2026, h => h.Name == "Martin Luther King Jr. Day" && h.Date == new DateOnly(2026, 1, 19));
        Assert.Contains(holidays2026, h => h.Name == "Presidents' Day" && h.Date == new DateOnly(2026, 2, 16));
        Assert.Contains(holidays2026, h => h.Name == "Memorial Day" && h.Date == new DateOnly(2026, 5, 25));
        Assert.Contains(holidays2026, h => h.Name == "Juneteenth" && h.Date == new DateOnly(2026, 6, 19));
        // July 4, 2026 is Saturday -> observed Friday July 3, 2026
        Assert.Contains(holidays2026, h => h.Name == "Independence Day" && h.Date == new DateOnly(2026, 7, 3) && h.IsObserved);
        Assert.Contains(holidays2026, h => h.Name == "Labor Day" && h.Date == new DateOnly(2026, 9, 7));
        Assert.Contains(holidays2026, h => h.Name.StartsWith("Columbus Day", StringComparison.Ordinal) && h.Date == new DateOnly(2026, 10, 12));
        Assert.Contains(holidays2026, h => h.Name == "Veterans Day" && h.Date == new DateOnly(2026, 11, 11));
        Assert.Contains(holidays2026, h => h.Name == "Thanksgiving Day" && h.Date == new DateOnly(2026, 11, 26));
        Assert.Contains(holidays2026, h => h.Name == "Christmas Day" && h.Date == new DateOnly(2026, 12, 25));

        // 2028-01-01 is Saturday -> observed Friday Dec 31, 2027
        Assert.True(UsHolidayCalendar.TryGetHoliday(new DateOnly(2027, 12, 31), out var nydObs));
        Assert.NotNull(nydObs);
        Assert.True(nydObs!.IsObserved);

        // 2023-01-01 is Sunday -> observed Monday Jan 2, 2023
        Assert.True(UsHolidayCalendar.TryGetHoliday(new DateOnly(2023, 1, 2), out var nydMon));
        Assert.NotNull(nydMon);
        Assert.True(nydMon!.IsObserved);
    }

    [Fact]
    public async Task SchemaPatcher_EnsureCalendarScheduleSchema_IsIdempotentAndMatchesFreshModel()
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
                INSERT INTO Projects (Id, Name, CreatedAt, UpdatedAt)
                    VALUES (1, 'Legacy Project', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        SchemaPatcher.EnsureCalendarScheduleSchema(conn);
        SchemaPatcher.EnsureCalendarScheduleSchema(conn);

        var projectCols = await GetColumnsAsync(conn, "Projects");
        Assert.Contains("WorkingHoursPerDay", projectCols);
        Assert.Contains("WorkdayStartTime", projectCols);
        Assert.Contains("ExcludeUsHolidaysInForecast", projectCols);

        var ptoCols = await GetColumnsAsync(conn, "ProjectTimeOffEntries");
        Assert.Contains("StartDate", ptoCols);
        Assert.Contains("EndDate", ptoCols);
        Assert.Contains("HoursOff", ptoCols);
    }

    [Fact]
    public void Calculator_SkipsUsHolidays_AutoAdjustsForTimeOff_AndScalesWorkingHours()
    {
        // Dec 23 (Wed) reference date; Christmas Dec 25 (Fri) is blocked when ExcludeUsHolidaysInForecast=true
        var asOf = new DateOnly(2026, 12, 23);
        var project = new Project
        {
            Id = 50,
            Name = "Holiday & PTO Schedule",
            TargetVelocityPointsPerDay = 6.0,
            WorkingHoursPerDay = 8.0,
            ExcludeUsHolidaysInForecast = true,
            IncludeWeekendsInForecast = false
        };
        var feature = new Feature { Id = 1, ProjectId = 50, Name = "Phase 1", SortOrder = 1 };
        var tasks = new List<TaskItem>
        {
            new() { Id = 1, FeatureId = 1, Name = "Deliverable A", StoryPoints = 12, Status = WorkStatus.Todo, CompletionOrder = 1 }
        };

        // 12 pts @ 6 pts/day = 2 workdays: Thu Dec 24 (6 pts), skip Fri Dec 25 (Christmas) + Sat/Sun (26-27), Mon Dec 28 (6 pts)
        var withHoliday = ProjectVelocityCalculator.Calculate(project, [feature], tasks, asOfDate: asOf);
        Assert.Equal(new DateOnly(2026, 12, 28), withHoliday.ProjectedCompletionDate);
        Assert.Contains(withHoliday.BlockedHolidaysInForecast, h => h.Date == new DateOnly(2026, 12, 25));

        var bar = Assert.Single(withHoliday.ScheduledTasks);
        Assert.Equal(2, bar.ActiveSegments.Count); // Split across Dec 25–27!
        Assert.Equal(new DateRangeSegment(new DateOnly(2026, 12, 24), new DateOnly(2026, 12, 24)), bar.ActiveSegments[0]);
        Assert.Equal(new DateRangeSegment(new DateOnly(2026, 12, 28), new DateOnly(2026, 12, 28)), bar.ActiveSegments[1]);

        // Disabling US holiday blocking -> finishes Dec 25 directly
        project.ExcludeUsHolidaysInForecast = false;
        var withoutHoliday = ProjectVelocityCalculator.Calculate(project, [feature], tasks, asOfDate: asOf);
        Assert.Equal(new DateOnly(2026, 12, 25), withoutHoliday.ProjectedCompletionDate);
        Assert.Empty(withoutHoliday.BlockedHolidaysInForecast);

        // Re-enable US holidays + add Full-Day PTO on Thu Dec 24 -> skips Dec 24 (PTO) & Dec 25 (Holiday) & Dec 26-27 (Weekend) -> finishes Tue Dec 29!
        project.ExcludeUsHolidaysInForecast = true;
        var fullPto = new ProjectTimeOff
        {
            Id = 1,
            ProjectId = 50,
            Title = "Christmas Eve Off",
            StartDate = new DateOnly(2026, 12, 24),
            EndDate = new DateOnly(2026, 12, 24),
            HoursOff = null
        };
        var withPto = ProjectVelocityCalculator.Calculate(project, [feature], tasks, asOfDate: asOf, timeOffEntries: [fullPto]);
        Assert.Equal(new DateOnly(2026, 12, 29), withPto.ProjectedCompletionDate);
        Assert.Equal(1, withPto.TimeOffDaysInForecast);

        // Partial PTO: 4h off on Dec 24 out of 8h -> burns 3 pts on Dec 24, 6 pts on Dec 28, remaining 3 pts on Dec 29
        var partialPto = new ProjectTimeOff
        {
            Id = 2,
            ProjectId = 50,
            Title = "Half Day Off",
            StartDate = new DateOnly(2026, 12, 24),
            EndDate = new DateOnly(2026, 12, 24),
            HoursOff = 4.0
        };
        var withPartial = ProjectVelocityCalculator.Calculate(project, [feature], tasks, asOfDate: asOf, timeOffEntries: [partialPto]);
        Assert.Equal(new DateOnly(2026, 12, 29), withPartial.ProjectedCompletionDate);
        Assert.Equal(3, withPartial.EstimatedWorkdaysRemaining);

        // Halving WorkingHoursPerDay (8h -> 4h) scales effective velocity from 6 -> 3 pts/day and doubles workdays (2 -> 4)
        var partTime = ProjectVelocityCalculator.Calculate(
            project,
            [feature],
            tasks,
            asOfDate: asOf,
            overrideWorkingHoursPerDay: 4.0);
        Assert.Equal(3.0, partTime.EffectivePointsPerDay);
        Assert.Equal(4, partTime.EstimatedWorkdaysRemaining);
        Assert.Equal(new DateOnly(2026, 12, 30), partTime.ProjectedCompletionDate);
    }

    [Fact]
    public async Task RestEndpoints_ManageTimeOffAndScheduleSettings_AndRecalculateVelocity()
    {
        using var factory = new SqliteTestFactory();
        int projectId;

        using (var db = factory.CreateDbContext())
        {
            var project = new Project
            {
                Name = "Calendar API Test",
                TargetVelocityPointsPerDay = 6.0,
                WorkingHoursPerDay = 8.0,
                ExcludeUsHolidaysInForecast = true
            };
            var feature = new Feature { Name = "Phase 1", Project = project, SortOrder = 1 };
            var task = new TaskItem { Name = "Build", Feature = feature, StoryPoints = 12, Status = WorkStatus.Todo };
            db.Add(task);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        await using var host = await CalendarEndpointHost.StartAsync(factory);

        // PATCH working hours & start time -> validates bounds & updates velocity
        using (var badHours = await host.Client.PatchAsJsonAsync(
            $"/api/projects/{projectId}/velocity",
            new { workingHoursPerDay = 20.0, actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badHours.StatusCode);
        }

        using (var patchSchedule = await host.Client.PatchAsJsonAsync(
            $"/api/projects/{projectId}/velocity",
            new { workingHoursPerDay = 4.0, workdayStartTime = "09:00", excludeUsHolidaysInForecast = true, actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.OK, patchSchedule.StatusCode);
            var snap = await patchSchedule.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            Assert.Equal(4.0, snap.GetProperty("workingHoursPerDay").GetDouble());
            Assert.Equal("09:00", snap.GetProperty("workdayStartTime").GetString());
            Assert.Equal(3.0, snap.GetProperty("effectivePointsPerDay").GetDouble());
            Assert.Equal(4, snap.GetProperty("estimatedWorkdaysRemaining").GetInt32());
        }

        // Reject invalid Time Off range
        var tomorrow = DateOnly.FromDateTime(DateTime.Now).AddDays(1);
        using (var badPto = await host.Client.PostAsJsonAsync(
            $"/api/projects/{projectId}/time-off",
            new { title = "Bad", startDate = tomorrow.AddDays(3).ToString("yyyy-MM-dd"), endDate = tomorrow.ToString("yyyy-MM-dd"), actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badPto.StatusCode);
        }

        // Create Time Off entry & confirm velocity shifts completion date forward
        var baselineVel = await host.Client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/velocity", JsonOpts);
        var baselineFinish = baselineVel.GetProperty("projectedCompletionDate").GetString();

        // Find first non-weekend non-holiday workday starting tomorrow
        var blockDay = tomorrow;
        while (blockDay.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || UsHolidayCalendar.TryGetHoliday(blockDay, out _))
            blockDay = blockDay.AddDays(1);

        int createdEntryId;
        using (var createPto = await host.Client.PostAsJsonAsync(
            $"/api/projects/{projectId}/time-off",
            new { title = "Planned Leave", startDate = blockDay.ToString("yyyy-MM-dd"), endDate = blockDay.ToString("yyyy-MM-dd"), actor = "Tester" }))
        {
            Assert.Equal(HttpStatusCode.Created, createPto.StatusCode);
            var body = await createPto.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            createdEntryId = body.GetProperty("entry").GetProperty("id").GetInt32();
            var shiftedFinish = body.GetProperty("velocity").GetProperty("projectedCompletionDate").GetString();
            Assert.NotEqual(baselineFinish, shiftedFinish);
        }

        // GET time-off list includes created entry + US holidays
        using (var getOff = await host.Client.GetAsync($"/api/projects/{projectId}/time-off?year=2026"))
        {
            Assert.Equal(HttpStatusCode.OK, getOff.StatusCode);
            var listJson = await getOff.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            Assert.Single(listJson.GetProperty("timeOffEntries").EnumerateArray());
            Assert.True(listJson.GetProperty("usHolidays").GetArrayLength() >= 11);
        }

        // DELETE time off restores original finish date
        using (var delOff = await host.Client.DeleteAsync($"/api/projects/{projectId}/time-off/{createdEntryId}?actor=Tester"))
        {
            Assert.Equal(HttpStatusCode.OK, delOff.StatusCode);
            var body = await delOff.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            var restoredFinish = body.GetProperty("velocity").GetProperty("projectedCompletionDate").GetString();
            Assert.Equal(baselineFinish, restoredFinish);
        }
    }

    private static async Task<List<string>> GetColumnsAsync(SqliteConnection conn, string table)
    {
        var cols = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{table}')";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            cols.Add(reader.GetString(1));
        return cols;
    }

    private sealed class CalendarEndpointHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }

        private CalendarEndpointHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public static async Task<CalendarEndpointHost> StartAsync(SqliteTestFactory factory)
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
                await app.StartAsync();
                return new CalendarEndpointHost(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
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
