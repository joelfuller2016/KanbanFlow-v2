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
using ModelContextProtocol;

namespace KanbanFlow.Tests;

/// <summary>
/// Card types: the list a project defines, and the type each card holds. The rules live in
/// <see cref="CardTypeCatalog"/> and <see cref="TaskService"/>, so REST, both MCP servers and the
/// UI follow the same list.
/// </summary>
public sealed class CardTypeTests
{
    // ── The project's list ────────────────────────────────────────────────────────────────────

    [Fact]
    public void Resolve_UsesTheDefaultsUntilAProjectDefinesItsOwn()
    {
        Assert.Equal(CardTypeCatalog.Defaults, CardTypeCatalog.Resolve(null));
        Assert.Equal(CardTypeCatalog.Defaults, CardTypeCatalog.Resolve(" \n "));
        Assert.Equal(["Incident", "Change request"], CardTypeCatalog.Resolve("Incident\nChange request"));
    }

    [Fact]
    public void TryNormalizeList_TrimsKeepsOrderAndDropsBlankLines()
    {
        Assert.True(CardTypeCatalog.TryNormalizeList(CardTypeCatalog.SplitLines(" Bug \r\n\r\n  Spike\n"), out var stored, out _));
        Assert.Equal("Bug\nSpike", stored);
    }

    [Fact]
    public void TryNormalizeList_StoresNullForAnEmptyListAndForTheUnchangedDefaults()
    {
        Assert.True(CardTypeCatalog.TryNormalizeList([], out var empty, out _));
        Assert.Null(empty);
        Assert.True(CardTypeCatalog.TryNormalizeList(CardTypeCatalog.Defaults, out var defaults, out _));
        Assert.Null(defaults);
        // The order is the dropdown's order, so the same names in another order is a real change.
        Assert.True(CardTypeCatalog.TryNormalizeList(CardTypeCatalog.Defaults.Reverse(), out var reordered, out _));
        Assert.NotNull(reordered);
    }

    [Fact]
    public void TryNormalizeList_RefusesDuplicatesLongNamesLineBreaksAndTooManyTypes()
    {
        Assert.False(CardTypeCatalog.TryNormalizeList(["Bug", "bug"], out _, out var duplicate));
        Assert.Contains("more than once", duplicate);
        Assert.False(CardTypeCatalog.TryNormalizeList([new string('x', CardTypeCatalog.MaxNameLength + 1)], out _, out var tooLong));
        Assert.Contains("too long", tooLong);
        Assert.False(CardTypeCatalog.TryNormalizeList(["Bug\nTask"], out _, out var lineBreak));
        Assert.Contains("line breaks", lineBreak);
        Assert.False(CardTypeCatalog.TryNormalizeList(
            Enumerable.Range(0, CardTypeCatalog.MaxTypes + 1).Select(i => $"Type {i}"), out _, out var tooMany));
        Assert.Contains("at most", tooMany);
    }

    [Fact]
    public void OptionsFor_AddsACardsOwnTypeOnlyWhenTheListNoLongerHasIt()
    {
        Assert.Equal(["Bug", "Spike"], CardTypeCatalog.OptionsFor("Bug\nSpike", "Bug"));
        Assert.Equal(["Bug", "Spike"], CardTypeCatalog.OptionsFor("Bug\nSpike", null));
        Assert.Equal(["Bug", "Spike", "Epic"], CardTypeCatalog.OptionsFor("Bug\nSpike", "Epic"));
    }

    // ── Cards ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Create_StoresTheListsSpelling_AndNoTypeByDefault()
    {
        using var factory = new SqliteTestFactory();
        var (_, featureId) = await SeedAsync(factory, "Bug\nSpike");
        var service = new TaskService(factory);

        var typed = await service.CreateAsync(new TaskCreate(featureId, "Typed", CardType: " bug "), "tester");
        var untyped = await service.CreateAsync(new TaskCreate(featureId, "Untyped"), "tester");

        Assert.Equal("Bug", typed.CardType);
        Assert.Null(untyped.CardType);
    }

    [Fact]
    public async Task CreateAndUpdate_RefuseATypeThatIsNotOnTheProjectsList()
    {
        using var factory = new SqliteTestFactory();
        var (_, featureId) = await SeedAsync(factory, "Incident");
        var service = new TaskService(factory);

        var refused = await Assert.ThrowsAsync<ValidationException>(
            () => service.CreateAsync(new TaskCreate(featureId, "Card", CardType: "Bug"), "tester"));
        Assert.Contains("Incident", refused.Message);

        var task = await service.CreateAsync(new TaskCreate(featureId, "Card"), "tester");
        await Assert.ThrowsAsync<ValidationException>(
            () => service.UpdateAsync(task.Id, new TaskUpdate(Name: "Renamed", CardType: "Bug"), "tester"));

        await using var db = factory.CreateDbContext();
        var saved = await db.Tasks.SingleAsync();
        Assert.Equal("Card", saved.Name);
        Assert.Null(saved.CardType);
    }

    [Fact]
    public async Task Update_SetsKeepsAndClearsTheType_AndAuditsEachChange()
    {
        using var factory = new SqliteTestFactory();
        var (_, featureId) = await SeedAsync(factory, null);
        var service = new TaskService(factory);
        var task = await service.CreateAsync(new TaskCreate(featureId, "Card"), "tester");

        Assert.Equal("Bug", (await service.UpdateAsync(task.Id, new TaskUpdate(CardType: "Bug"), "tester")).CardType);
        Assert.Equal("Bug", (await service.UpdateAsync(task.Id, new TaskUpdate(Name: "Renamed"), "tester")).CardType);
        Assert.Null((await service.UpdateAsync(task.Id, new TaskUpdate(CardType: ""), "tester")).CardType);

        await using var db = factory.CreateDbContext();
        var typeEvents = await db.ActivityEvents
            .Where(e => e.EntityId == task.Id && e.EventType == "TaskUpdated" && e.Message!.Contains("CardType"))
            .OrderBy(e => e.Id)
            .ToListAsync();
        Assert.Equal(2, typeEvents.Count);
        Assert.All(typeEvents, e => Assert.Equal("tester", e.Actor));
        Assert.Contains("\"cardType\":\"Bug\"", typeEvents[0].AfterJson);
    }

    [Fact]
    public async Task ACardKeepsATypeTakenOffTheList_ButOtherCardsCannotUseIt()
    {
        using var factory = new SqliteTestFactory();
        var (projectId, featureId) = await SeedAsync(factory, "Bug\nSpike");
        var service = new TaskService(factory);
        var spike = await service.CreateAsync(new TaskCreate(featureId, "Old spike", CardType: "Spike"), "tester");
        var other = await service.CreateAsync(new TaskCreate(featureId, "Other"), "tester");
        await SetProjectTypesAsync(factory, projectId, "Bug");

        // The edit dialog sends every field back, including a type that is no longer offered.
        var edited = await service.UpdateAsync(spike.Id, new TaskUpdate(Name: "Renamed spike", CardType: "Spike"), "tester");
        Assert.Equal("Renamed spike", edited.Name);
        Assert.Equal("Spike", edited.CardType);
        await Assert.ThrowsAsync<ValidationException>(
            () => service.UpdateAsync(other.Id, new TaskUpdate(CardType: "Spike"), "tester"));
    }

    [Fact]
    public async Task ACardCanTakeANewSpellingOfItsType()
    {
        using var factory = new SqliteTestFactory();
        var (projectId, featureId) = await SeedAsync(factory, "bug");
        var service = new TaskService(factory);
        var task = await service.CreateAsync(new TaskCreate(featureId, "Card", CardType: "bug"), "tester");
        await SetProjectTypesAsync(factory, projectId, "Bug");

        Assert.Equal("Bug", (await service.UpdateAsync(task.Id, new TaskUpdate(CardType: "Bug"), "tester")).CardType);
    }

    // ── Older databases ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void SchemaPatcher_AddsBothColumnsOnce_AndLeavesExistingRowsUntyped()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Exec(connection, """
            CREATE TABLE "Projects" ("Id" INTEGER PRIMARY KEY, "Name" TEXT NOT NULL);
            CREATE TABLE "Tasks" ("Id" INTEGER PRIMARY KEY, "Name" TEXT NOT NULL);
            INSERT INTO "Projects" VALUES (1, 'Old project');
            INSERT INTO "Tasks" VALUES (1, 'Old card');
            """);

        SchemaPatcher.EnsureCardTypeColumns(connection);
        SchemaPatcher.EnsureCardTypeColumns(connection);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p."Name", p."CardTypes", t."Name", t."CardType" FROM "Projects" p, "Tasks" t
            """;
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("Old project", reader.GetString(0));
        Assert.True(reader.IsDBNull(1));
        Assert.Equal("Old card", reader.GetString(2));
        Assert.True(reader.IsDBNull(3));
    }

    // ── REST and native MCP ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Rest_DefinesTheList_AndReturnsEachCardsType()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartApiAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var project = await ReadJson(await client.PostAsJsonAsync("/api/projects", new { name = "P" }), HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetInt32();
        Assert.Equal(CardTypeCatalog.Defaults, Types(project));

        var updated = await ReadJson(await client.PutAsJsonAsync($"/api/projects/{projectId}",
            new { cardTypes = new[] { "Incident", "Bug" } }), HttpStatusCode.OK);
        Assert.Equal(["Incident", "Bug"], Types(updated));
        var listed = await ReadJson(await client.GetAsync("/api/projects"), HttpStatusCode.OK);
        Assert.Equal(["Incident", "Bug"], Types(listed[0]));
        // A project update that does not mention the list keeps it.
        var renamed = await ReadJson(await client.PutAsJsonAsync($"/api/projects/{projectId}", new { name = "P2" }), HttpStatusCode.OK);
        Assert.Equal(["Incident", "Bug"], Types(renamed));
        await ReadJson(await client.PutAsJsonAsync($"/api/projects/{projectId}",
            new { cardTypes = new[] { "Bug", "BUG" } }), HttpStatusCode.UnprocessableEntity);

        var feature = await ReadJson(await client.PostAsJsonAsync($"/api/projects/{projectId}/features", new { name = "F" }), HttpStatusCode.Created);
        var featureId = feature.GetProperty("id").GetInt32();
        await ReadJson(await client.PostAsJsonAsync($"/api/features/{featureId}/tasks",
            new { name = "Bad", cardType = "Chore" }), HttpStatusCode.UnprocessableEntity);
        var task = await ReadJson(await client.PostAsJsonAsync($"/api/features/{featureId}/tasks",
            new { name = "Card", cardType = "incident" }), HttpStatusCode.Created);
        Assert.Equal("Incident", task.GetProperty("cardType").GetString());

        var taskId = task.GetProperty("id").GetInt32();
        var put = await ReadJson(await client.PutAsJsonAsync($"/api/tasks/{taskId}", new { name = "Card", cardType = "Bug" }), HttpStatusCode.OK);
        Assert.Equal("Bug", put.GetProperty("cardType").GetString());
        var got = await ReadJson(await client.GetAsync($"/api/tasks/{taskId}"), HttpStatusCode.OK);
        Assert.Equal("Bug", got.GetProperty("cardType").GetString());
        // Every list a client reads cards from carries the type too.
        var featureTasks = await ReadJson(await client.GetAsync($"/api/features/{featureId}/tasks"), HttpStatusCode.OK);
        Assert.Equal("Bug", featureTasks[0].GetProperty("cardType").GetString());
        var projectTasks = await ReadJson(await client.GetAsync($"/api/projects/{projectId}/tasks"), HttpStatusCode.OK);
        Assert.Equal("Bug", projectTasks[0].GetProperty("cardType").GetString());
        var step = await ReadJson(await client.GetAsync($"/api/tasks/{taskId}/context"), HttpStatusCode.OK);
        Assert.Equal("Bug", step.GetProperty("task").GetProperty("cardType").GetString());
        var query = await ReadJson(await client.GetAsync($"/api/tasks?projectId={projectId}"), HttpStatusCode.OK);
        Assert.Equal("Bug", query.GetProperty("items")[0].GetProperty("cardType").GetString());

        var restored = await ReadJson(await client.PutAsJsonAsync($"/api/projects/{projectId}",
            new { cardTypes = Array.Empty<string>() }), HttpStatusCode.OK);
        Assert.Equal(CardTypeCatalog.Defaults, Types(restored));

        static string[] Types(JsonElement element) =>
            [.. element.GetProperty("cardTypes").EnumerateArray().Select(t => t.GetString()!)];
    }

    [Fact]
    public async Task NativeMcp_DefinesTheList_AndSetsACardsType()
    {
        using var factory = new SqliteTestFactory();
        var service = new TaskService(factory);
        var project = await KanbanMcpTools.CreateProject(factory, "P", cardTypes: ["Incident", "Bug"], actor: "agent");
        Assert.Equal(["Incident", "Bug"], project.CardTypes);
        var feature = new Feature { ProjectId = project.Id, Name = "F" };
        await using (var db = factory.CreateDbContext())
        {
            db.Features.Add(feature);
            await db.SaveChangesAsync();
        }

        var created = await KanbanMcpTools.CreateTask(service, feature.Id, "Card", cardType: "incident");
        Assert.Equal("Incident", created.CardType);
        var changed = await KanbanMcpTools.UpdateTask(service, created.Id, new TaskUpdate(CardType: "Bug"));
        Assert.Equal("Bug", changed.CardType);
        Assert.Equal("Bug", (await KanbanMcpTools.GetTask(factory, created.Id)).CardType);
        Assert.Equal("Bug", (await KanbanMcpTools.GetStepContext(factory, created.Id)).Task.CardType);
        var context = await KanbanMcpTools.GetProjectContext(factory, project.Id);
        Assert.Equal(["Incident", "Bug"], context.CardTypes);
        Assert.Equal("Bug", Assert.Single(context.Tasks).CardType);
        await Assert.ThrowsAsync<McpException>(() => KanbanMcpTools.CreateTask(service, feature.Id, "Bad", cardType: "Chore"));

        await Assert.ThrowsAsync<McpException>(() => KanbanMcpTools.UpdateProject(factory, project.Id, cardTypes: ["A", "a"]));
        var kept = await KanbanMcpTools.UpdateProject(factory, project.Id, name: "P2");
        Assert.Equal(["Incident", "Bug"], kept.CardTypes);
        var restored = await KanbanMcpTools.UpdateProject(factory, project.Id, cardTypes: []);
        Assert.Equal(CardTypeCatalog.Defaults, restored.CardTypes);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────

    private static async Task<(int ProjectId, int FeatureId)> SeedAsync(SqliteTestFactory factory, string? cardTypes)
    {
        await using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "F", Project = new Project { Name = "P", CardTypes = cardTypes } };
        db.Features.Add(feature);
        await db.SaveChangesAsync();
        return (feature.ProjectId, feature.Id);
    }

    private static async Task SetProjectTypesAsync(SqliteTestFactory factory, int projectId, string cardTypes)
    {
        await using var db = factory.CreateDbContext();
        (await db.Projects.SingleAsync(p => p.Id == projectId)).CardTypes = cardTypes;
        await db.SaveChangesAsync();
    }

    private static async Task<WebApplication> StartApiAsync(SqliteFileTestFactory factory)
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

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response, HttpStatusCode expected)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
            return JsonDocument.Parse(body).RootElement.Clone();
        }
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
