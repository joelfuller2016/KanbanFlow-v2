using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Mcp;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class ProjectCompanyAndHomeConfigTests
{
    [Fact]
    public void TryNormalize_TrimsBlanksAndRejectsInvalidValues()
    {
        Assert.True(ProjectCompanyHelper.TryNormalize(null, out var nullOut, out var nullErr));
        Assert.Null(nullOut);
        Assert.Null(nullErr);

        Assert.True(ProjectCompanyHelper.TryNormalize("   \t ", out var blankOut, out var blankErr));
        Assert.Null(blankOut);
        Assert.Null(blankErr);

        Assert.True(ProjectCompanyHelper.TryNormalize("  BrewTopia  ", out var validOut, out var validErr));
        Assert.Equal("BrewTopia", validOut);
        Assert.Null(validErr);

        var maxLen = new string('A', ProjectCompanyHelper.MaxLength);
        Assert.True(ProjectCompanyHelper.TryNormalize(maxLen, out var maxOut, out _));
        Assert.Equal(maxLen, maxOut);

        Assert.False(ProjectCompanyHelper.TryNormalize(new string('A', ProjectCompanyHelper.MaxLength + 1), out _, out var lenErr));
        Assert.Contains("120", lenErr);

        Assert.False(ProjectCompanyHelper.TryNormalize("Bad\nCompany", out _, out var ctrlErr));
        Assert.Contains("control characters", ctrlErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GroupByCompany_GroupsCaseInsensitively_SortsAlphabetically_AndPlacesUnassignedLast()
    {
        var items = new[]
        {
            (Name: "Zeta", Company: (string?)null),
            (Name: "SBE Portal", Company: "  SBE  "),
            (Name: "Fleetview", Company: "brewtopia"),
            (Name: "Integration", Company: "BrewTopia"),
            (Name: "Payroll", Company: "BrewTopia"),
            (Name: "Hub", Company: "Heystack"),
            (Name: "Scratch", Company: "   "),
        };

        var groups = ProjectCompanyHelper.GroupByCompany(items, x => x.Company);

        Assert.Equal(4, groups.Count);
        Assert.Equal("BrewTopia", groups[0].Label);
        Assert.False(groups[0].IsUnassigned);
        Assert.Equal(3, groups[0].Items.Count);

        Assert.Equal("Heystack", groups[1].Label);
        Assert.Single(groups[1].Items);

        Assert.Equal("SBE", groups[2].Label);
        Assert.Single(groups[2].Items);

        Assert.Equal(ProjectCompanyHelper.UnassignedLabel, groups[3].Label);
        Assert.Equal(string.Empty, groups[3].Key);
        Assert.True(groups[3].IsUnassigned);
        Assert.Equal(2, groups[3].Items.Count);

        var distinct = ProjectCompanyHelper.DistinctCompanies(items.Select(x => x.Company));
        Assert.Equal(["BrewTopia", "Heystack", "SBE"], distinct);
    }

    [Fact]
    public void SchemaPatcher_EnsureProjectSyncColumns_AddsCompanyColumnIdempotently()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE Projects (
                    Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    Description TEXT NULL,
                    Goals TEXT NULL,
                    Readme TEXT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                INSERT INTO Projects (Name, CreatedAt, UpdatedAt)
                VALUES ('Legacy Portfolio', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                """;
            cmd.ExecuteNonQuery();
        }

        SchemaPatcher.EnsureProjectSyncColumns(connection);
        SchemaPatcher.EnsureProjectSyncColumns(connection);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info('Projects')";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        Assert.Contains("Company", columns);
    }

    [Fact]
    public async Task ProjectRestSummaryAndMcp_RoundTripFilterAndPartiallyUpdateCompanyAndScheduleConfig()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartMinimalApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // Reject invalid company on POST
        using (var badCompanyPost = await client.PostAsJsonAsync("/api/projects", new
        {
            name = "Invalid Company Project",
            company = new string('X', ProjectCompanyHelper.MaxLength + 1)
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badCompanyPost.StatusCode);
        }

        using (var ctrlCompanyPost = await client.PostAsJsonAsync("/api/projects", new
        {
            name = "Control Char Company",
            company = "Acme\nCorp"
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, ctrlCompanyPost.StatusCode);
        }

        int brewId;
        using (var postBrew = await client.PostAsJsonAsync("/api/projects", new
        {
            name = "BrewTopia Integration",
            company = "  BrewTopia  ",
            repositoryName = "joelfuller2016/brewtopia",
            repositoryUrl = "https://github.com/joelfuller2016/brewtopia",
            targetVelocityPointsPerDay = 12.5,
            includeWeekendsInForecast = true,
            excludeUsHolidaysInForecast = false
        }))
        {
            Assert.Equal(HttpStatusCode.Created, postBrew.StatusCode);
            var created = await postBrew.Content.ReadFromJsonAsync<JsonElement>();
            brewId = created.GetProperty("id").GetInt32();
            Assert.Equal("BrewTopia", created.GetProperty("company").GetString());
            Assert.False(created.GetProperty("excludeUsHolidaysInForecast").GetBoolean());
        }

        int sbeId;
        using (var postSbe = await client.PostAsJsonAsync("/api/projects", new
        {
            name = "SBE Modernization",
            company = "SBE"
        }))
        {
            Assert.Equal(HttpStatusCode.Created, postSbe.StatusCode);
            var created = await postSbe.Content.ReadFromJsonAsync<JsonElement>();
            sbeId = created.GetProperty("id").GetInt32();
            Assert.Equal("SBE", created.GetProperty("company").GetString());
            Assert.True(created.GetProperty("excludeUsHolidaysInForecast").GetBoolean());
        }

        // Filter GET /api/projects?company=... case-insensitively
        using (var filteredResp = await client.GetAsync("/api/projects?company=brewtopia"))
        {
            Assert.Equal(HttpStatusCode.OK, filteredResp.StatusCode);
            var list = await filteredResp.Content.ReadFromJsonAsync<JsonElement>();
            var item = Assert.Single(list.EnumerateArray());
            Assert.Equal(brewId, item.GetProperty("id").GetInt32());
            Assert.Equal("BrewTopia", item.GetProperty("company").GetString());
            Assert.Equal(12.5, item.GetProperty("targetVelocityPointsPerDay").GetDouble());
            Assert.True(item.GetProperty("includeWeekendsInForecast").GetBoolean());
            Assert.False(item.GetProperty("excludeUsHolidaysInForecast").GetBoolean());
        }

        // Verify ProjectSummaryService directly
        await using (var db = await factory.CreateDbContextAsync())
        {
            var summaries = await ProjectSummaryService.LoadAsync(db);
            var brewSummary = Assert.Single(summaries, s => s.Id == brewId);
            Assert.Equal("BrewTopia", brewSummary.Company);
            Assert.Equal(12.5, brewSummary.TargetVelocityPointsPerDay);
            Assert.True(brewSummary.IncludeWeekendsInForecast);
            Assert.False(brewSummary.ExcludeUsHolidaysInForecast);
        }

        // Verify GET /api/projects/{id} and /context
        using (var getResp = await client.GetAsync($"/api/projects/{brewId}"))
        {
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            var proj = await getResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("BrewTopia", proj.GetProperty("company").GetString());
            Assert.False(proj.GetProperty("excludeUsHolidaysInForecast").GetBoolean());
        }

        using (var ctxResp = await client.GetAsync($"/api/projects/{brewId}/context"))
        {
            Assert.Equal(HttpStatusCode.OK, ctxResp.StatusCode);
            var ctxProj = (await ctxResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("project");
            Assert.Equal("BrewTopia", ctxProj.GetProperty("company").GetString());
            Assert.False(ctxProj.GetProperty("excludeUsHolidaysInForecast").GetBoolean());
        }

        // Native MCP ListProjects + GetProjectContext
        var mcpFiltered = await KanbanMcpTools.ListProjects(factory, company: "BREWtopia");
        var mcpBrew = Assert.Single(mcpFiltered);
        Assert.Equal(brewId, mcpBrew.Id);
        Assert.Equal("BrewTopia", mcpBrew.Company);

        var mcpCtx = await KanbanMcpTools.GetProjectContext(factory, brewId);
        Assert.Equal("BrewTopia", mcpCtx.Company);

        // Native MCP UpdateProject partial update + clear + invalid guard
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
            KanbanMcpTools.UpdateProject(factory, sbeId, company: "Bad\tCompany", actor: "Joel Fuller"));

        var mcpUpdated = await KanbanMcpTools.UpdateProject(
            factory,
            sbeId,
            company: "  State of Illinois (SBE)  ",
            targetVelocityPointsPerDay: 14.25,
            includeWeekendsInForecast: true,
            excludeUsHolidaysInForecast: false,
            actor: "Joel Fuller");
        Assert.Equal("State of Illinois (SBE)", mcpUpdated.Company);
        Assert.Equal(14.25, mcpUpdated.TargetVelocityPointsPerDay);
        Assert.True(mcpUpdated.IncludeWeekendsInForecast);
        Assert.False(mcpUpdated.ExcludeUsHolidaysInForecast);

        // Partial PUT omitting Company preserves it
        using (var partialPut = await client.PutAsJsonAsync($"/api/projects/{sbeId}", new
        {
            name = "SBE Modernization v2"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, partialPut.StatusCode);
            var updated = await partialPut.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("State of Illinois (SBE)", updated.GetProperty("company").GetString());
        }

        // PUT with invalid company returns 422
        using (var invalidPut = await client.PutAsJsonAsync($"/api/projects/{sbeId}", new
        {
            name = "SBE Modernization v2",
            company = new string('Z', ProjectCompanyHelper.MaxLength + 1)
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidPut.StatusCode);
        }

        // PUT with whitespace company clears back to null
        using (var clearPut = await client.PutAsJsonAsync($"/api/projects/{sbeId}", new
        {
            name = "SBE Modernization v2",
            company = "   "
        }))
        {
            Assert.Equal(HttpStatusCode.OK, clearPut.StatusCode);
            var cleared = await clearPut.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, cleared.GetProperty("company").ValueKind);
        }

        // MCP clearTargetVelocity clears velocity back to null
        var mcpClearedVel = await KanbanMcpTools.UpdateProject(
            factory,
            sbeId,
            clearTargetVelocity: true,
            actor: "Joel Fuller");
        Assert.Null(mcpClearedVel.TargetVelocityPointsPerDay);

        // Velocity values that round to zero (0.004) are rejected on both REST and MCP
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
            KanbanMcpTools.UpdateProject(factory, sbeId, targetVelocityPointsPerDay: 0.004, actor: "Joel Fuller"));

        using (var zeroRoundPut = await client.PutAsJsonAsync($"/api/projects/{sbeId}", new
        {
            targetVelocityPointsPerDay = 0.004
        }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, zeroRoundPut.StatusCode);
        }

        // PUT omitting Name preserves existing project Name while updating Company
        using (var nameOmittedPut = await client.PutAsJsonAsync($"/api/projects/{sbeId}", new
        {
            company = "SBE"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, nameOmittedPut.StatusCode);
            var updated = await nameOmittedPut.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("SBE Modernization v2", updated.GetProperty("name").GetString());
            Assert.Equal("SBE", updated.GetProperty("company").GetString());
        }

        // Native MCP CreateProject supports company and preserves Markdown indentation
        var createdNative = await KanbanMcpTools.CreateProject(
            factory,
            name: "Native Company Project",
            company: "Heystack",
            description: "  * Indented Markdown list",
            goals: "    Indented code or nested goal",
            actor: "Joel Fuller");
        Assert.Equal("Heystack", createdNative.Company);
        Assert.Equal("  * Indented Markdown list", createdNative.Description);
        Assert.Equal("    Indented code or nested goal", createdNative.Goals);

        // Native MCP UpdateProject preserves leading Markdown indentation too
        var updatedNative = await KanbanMcpTools.UpdateProject(
            factory,
            createdNative.Id,
            description: "  * Updated indented line",
            goals: "    Updated nested goal",
            actor: "Joel Fuller");
        Assert.Equal("  * Updated indented line", updatedNative.Description);
        Assert.Equal("    Updated nested goal", updatedNative.Goals);
    }

    private static async Task<WebApplication> StartMinimalApiAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<ITaskDependencyService, TaskDependencyService>();
        builder.Services.AddScoped<IIdeaService, IdeaService>();
        builder.Services.AddScoped<IMemoryService, MemoryService>();
        builder.Services.AddScoped<IExternalWorkItemService, ExternalWorkItemService>();
        builder.Services.AddSingleton<IMemorySearch>(_ => throw new NotSupportedException());

        var app = builder.Build();
        app.MapApiEndpoints();
        await app.StartAsync();
        return app;
    }
}
