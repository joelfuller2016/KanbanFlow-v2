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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests;

public sealed class OrchestratorDecisionTests
{
    [Fact]
    public void SchemaPatch_IsIdempotentOnAnExistingDatabase()
    {
        using var factory = new SqliteFileTestFactory();
        using var db = factory.CreateDbContext();
        db.Projects.Add(new Project { Name = "Keep me" });
        db.SaveChanges();
        OrchestratorDecisionSchema.EnsureSchema(db);
        OrchestratorDecisionSchema.EnsureSchema(db);
        Assert.Equal("Keep me", db.Projects.Single().Name);
        AssertTableShape(db);
    }

    [Fact]
    public void OldSchemaDatabase_UpgradesWithoutLosingExistingData()
    {
        var seed = Path.Combine(RepoRoot(), "seed", "kanbanflow.seed.db");
        var copy = Path.Combine(Path.GetTempPath(), $"kf-decision-upgrade-{Guid.NewGuid():N}.db");
        File.Copy(seed, copy);
        try
        {
            using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={copy};Pooling=False").Options);
            db.Database.OpenConnection();
            var projects = Scalar(db, "SELECT COUNT(*) FROM Projects");
            var tasks = Scalar(db, "SELECT COUNT(*) FROM Tasks");
            Assert.True(projects > 0 && tasks > 0);
            Assert.False(TableExists(db, "OrchestratorDecisions"));
            OrchestratorDecisionSchema.EnsureSchema(db);
            OrchestratorDecisionSchema.EnsureSchema(db);
            Assert.Equal(projects, Scalar(db, "SELECT COUNT(*) FROM Projects"));
            Assert.Equal(tasks, Scalar(db, "SELECT COUNT(*) FROM Tasks"));
            AssertTableShape(db);
        }
        finally
        {
            try { File.Delete(copy); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Post_RejectsInvalidBodies_AndAcceptsSpendAmount()
    {
        await using var host = await DecisionHost.StartAsync();
        async Task<HttpStatusCode> Post(object body) =>
            (await host.Client.PostAsJsonAsync("/api/fleet/decisions", body)).StatusCode;

        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Post(new { actor = "orch", kind = "requeue" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Post(new { actor = "orch", summary = "Missing kind" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Post(new { actor = "orch", kind = "requeue", summary = new string('x', 141) }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Post(new { actor = "orch", kind = "not-a-kind", summary = "Nope" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Post(new
        {
            actor = "orch", kind = "retry", summary = "Retry card", reverseAction = "not-an-action"
        }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Post(new { actor = "orch", kind = "spend", summary = "API credits" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Post(new { actor = "orch", kind = "spend", summary = "API credits", amountUsd = 0 }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Post(new
        {
            actor = "orch", kind = "requeue", summary = "Back in queue", amountUsd = 12.5
        }));

        var created = await host.Client.PostAsJsonAsync("/api/fleet/decisions", new
        {
            actor = "orch", kind = "spend", summary = "API credits", amountUsd = 12.5, reverseAction = "retry"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var row = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(12.5, row.GetProperty("amountUsd").GetDouble());
        Assert.Equal("spend", row.GetProperty("kind").GetString());

        var cleanup = await host.Client.PostAsJsonAsync("/api/fleet/decisions", new
        {
            actor = "orch", kind = "cleanup-stale", summary = "Returned stale card to queue"
        });
        Assert.Equal(HttpStatusCode.Created, cleanup.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await cleanup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("amountUsd").ValueKind);

        var listed = await host.Client.GetFromJsonAsync<JsonElement>("/api/fleet/decisions");
        var spend = Assert.Single(listed.GetProperty("decisions").EnumerateArray(), d => d.GetProperty("kind").GetString() == "spend");
        Assert.Equal(12.5, spend.GetProperty("amountUsd").GetDouble());
        var stale = Assert.Single(listed.GetProperty("decisions").EnumerateArray(), d => d.GetProperty("kind").GetString() == "cleanup-stale");
        Assert.Equal(JsonValueKind.Null, stale.GetProperty("amountUsd").ValueKind);
    }

    [Fact]
    public async Task Get_FiltersNewestFirst_AndCapsLimit()
    {
        await using var host = await DecisionHost.StartAsync();
        var clock = host.Clock;
        var start = clock.GetUtcNow();
        await host.Store.RecordAsync(new("orch", "requeue", TaskId: host.TaskId, Summary: "first", Audience: "orchestrator"));
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Store.RecordAsync(new("orch", "retry", TaskId: host.TaskId, Summary: "second", Audience: "owner"));
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Store.RecordAsync(new("orch", "merge", Summary: "third"));

        var newest = await host.Client.GetFromJsonAsync<JsonElement>("/api/fleet/decisions?limit=2");
        Assert.Equal(2, newest.GetProperty("decisions").GetArrayLength());
        Assert.Equal("third", newest.GetProperty("decisions")[0].GetProperty("summary").GetString());
        Assert.Equal("second", newest.GetProperty("decisions")[1].GetProperty("summary").GetString());

        var byTask = await host.Client.GetFromJsonAsync<JsonElement>($"/api/fleet/decisions?taskId={host.TaskId}");
        Assert.Equal(2, byTask.GetProperty("decisions").GetArrayLength());

        var byAudience = await host.Client.GetFromJsonAsync<JsonElement>("/api/fleet/decisions?audience=owner");
        Assert.Equal("second", Assert.Single(byAudience.GetProperty("decisions").EnumerateArray()).GetProperty("summary").GetString());

        var byStatus = await host.Client.GetFromJsonAsync<JsonElement>("/api/fleet/decisions?status=done");
        Assert.Equal(3, byStatus.GetProperty("decisions").GetArrayLength());

        using (var db = host.Factory.CreateDbContext())
        {
            db.OrchestratorDecisions.Add(new OrchestratorDecision
            {
                At = start.UtcDateTime, Actor = "orch", Kind = "defer", Summary = "snoozed request",
                Status = "deferred", Audience = "owner"
            });
            db.SaveChanges();
        }
        var unfiltered = await host.Client.GetFromJsonAsync<JsonElement>("/api/fleet/decisions");
        Assert.Contains(unfiltered.GetProperty("decisions").EnumerateArray(), d => d.GetProperty("summary").GetString() == "snoozed request");
        var deferredOnly = await host.Client.GetFromJsonAsync<JsonElement>("/api/fleet/decisions?status=deferred");
        Assert.Equal("snoozed request", Assert.Single(deferredOnly.GetProperty("decisions").EnumerateArray()).GetProperty("summary").GetString());

        var sinceAt = start.AddMinutes(1).AddSeconds(30).UtcDateTime.ToString("o");
        var since = await host.Client.GetFromJsonAsync<JsonElement>($"/api/fleet/decisions?since={Uri.EscapeDataString(sinceAt)}");
        Assert.Equal("third", Assert.Single(since.GetProperty("decisions").EnumerateArray()).GetProperty("summary").GetString());

        using (var db = host.Factory.CreateDbContext())
        {
            for (var i = 0; i < 210; i++)
                db.OrchestratorDecisions.Add(new OrchestratorDecision
                {
                    At = clock.GetUtcNow().UtcDateTime, Actor = "orch", Kind = "requeue", Summary = $"bulk {i}"
                });
            db.SaveChanges();
        }
        var capped = await host.Client.GetFromJsonAsync<JsonElement>("/api/fleet/decisions?limit=500");
        Assert.Equal(200, capped.GetProperty("decisions").GetArrayLength());
        var defaults = await host.Client.GetFromJsonAsync<JsonElement>("/api/fleet/decisions");
        Assert.Equal(50, defaults.GetProperty("decisions").GetArrayLength());
    }

    [Fact]
    public async Task Prune_RunsAtMostOnceADay_AndDropsRowsOlderThanNinetyDays()
    {
        using var factory = new SqliteTestFactory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var store = new OrchestratorDecisionStore(factory, clock, NullLogger<OrchestratorDecisionStore>.Instance);
        using (var db = factory.CreateDbContext())
        {
            db.OrchestratorDecisions.Add(new OrchestratorDecision
            {
                At = clock.GetUtcNow().UtcDateTime.AddDays(-91), Actor = "orch", Kind = "requeue", Summary = "old"
            });
            db.SaveChanges();
        }

        Assert.Empty(await store.ListAsync(new()));
        using (var db = factory.CreateDbContext())
        {
            Assert.Contains(db.ActivityEvents, e => e.Actor == "orchestrator-prune" && e.EntityType == nameof(OrchestratorDecision));
            db.OrchestratorDecisions.Add(new OrchestratorDecision
            {
                At = clock.GetUtcNow().UtcDateTime.AddDays(-91), Actor = "orch", Kind = "requeue", Summary = "still old"
            });
            db.SaveChanges();
        }

        clock.Advance(TimeSpan.FromHours(23));
        Assert.Equal("still old", Assert.Single(await store.ListAsync(new())).Summary);

        clock.Advance(TimeSpan.FromHours(2));
        Assert.Empty(await store.ListAsync(new()));
    }

    [Fact]
    public async Task Prune_KeepsOpenAndDeferredRowsOlderThanNinetyDays()
    {
        using var factory = new SqliteTestFactory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var store = new OrchestratorDecisionStore(factory, clock, NullLogger<OrchestratorDecisionStore>.Instance);
        var old = clock.GetUtcNow().UtcDateTime.AddDays(-100);
        using (var db = factory.CreateDbContext())
        {
            db.OrchestratorDecisions.AddRange(
                new OrchestratorDecision { At = old, Actor = "orch", Kind = "spend", Summary = "open spend", Status = "open", AmountUsd = 12.5 },
                new OrchestratorDecision { At = old, Actor = "orch", Kind = "defer", Summary = "snoozed", Status = "deferred" },
                new OrchestratorDecision { At = old, Actor = "orch", Kind = "requeue", Summary = "closed", Status = "done" });
            db.SaveChanges();
        }

        var listed = await store.ListAsync(new());
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, d => d.Summary == "open spend" && d.Status == "open");
        Assert.Contains(listed, d => d.Summary == "snoozed" && d.Status == "deferred");
        Assert.DoesNotContain(listed, d => d.Summary == "closed");
    }

    [Fact]
    public async Task McpTools_RecordAndListDecisions()
    {
        using var factory = new SqliteTestFactory();
        var store = new OrchestratorDecisionStore(factory, TimeProvider.System, NullLogger<OrchestratorDecisionStore>.Instance);
        var saved = await FleetMcpTools.RecordOrchestratorDecision(store, "orch", "review-approve", "Approved the PR");
        Assert.Equal("review-approve", saved.Kind);
        var listed = await FleetMcpTools.ListOrchestratorDecisions(store);
        Assert.Contains("Approved the PR", JsonSerializer.Serialize(listed));
        var rejected = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
            FleetMcpTools.RecordOrchestratorDecision(store, "orch", "spend", "Missing amount"));
        Assert.Contains("amountUsd", rejected.Message);
    }

    private static void AssertTableShape(AppDbContext db)
    {
        Assert.True(TableExists(db, "OrchestratorDecisions"));
        var columns = ColumnNames(db);
        Assert.Contains("AmountUsd", columns);
        Assert.Contains("Summary", columns);
        using var fk = db.Database.GetDbConnection().CreateCommand();
        fk.CommandText = "SELECT COUNT(*) FROM pragma_foreign_key_list('OrchestratorDecisions')";
        if (fk.Connection!.State != System.Data.ConnectionState.Open) fk.Connection.Open();
        Assert.Equal(0L, (long)fk.ExecuteScalar()!);
        foreach (var name in new[] { "IX_OrchestratorDecisions_At", "IX_OrchestratorDecisions_TaskId_At", "IX_OrchestratorDecisions_Status_Audience" })
        {
            using var index = db.Database.GetDbConnection().CreateCommand();
            index.CommandText = "SELECT \"unique\" FROM pragma_index_list('OrchestratorDecisions') WHERE name = $name";
            var p = index.CreateParameter();
            p.ParameterName = "$name";
            p.Value = name;
            index.Parameters.Add(p);
            Assert.Equal(0L, Convert.ToInt64(index.ExecuteScalar()));
        }
    }

    private static long Scalar(AppDbContext db, string sql)
    {
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static bool TableExists(AppDbContext db, string name)
    {
        db.Database.OpenConnection();
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        var p = command.CreateParameter();
        p.ParameterName = "$name";
        p.Value = name;
        command.Parameters.Add(p);
        return command.ExecuteScalar() is not null;
    }

    private static List<string> ColumnNames(AppDbContext db)
    {
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('OrchestratorDecisions')";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "KanbanFlow.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }

    private sealed class DecisionHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }
        public SqliteFileTestFactory Factory { get; }
        public OrchestratorDecisionStore Store { get; }
        public FakeTimeProvider Clock { get; }
        public int TaskId { get; }

        private DecisionHost(WebApplication app, HttpClient client, SqliteFileTestFactory factory,
            OrchestratorDecisionStore store, FakeTimeProvider clock, int taskId)
        {
            _app = app; Client = client; Factory = factory; Store = store; Clock = clock; TaskId = taskId;
        }

        public static async Task<DecisionHost> StartAsync()
        {
            var factory = new SqliteFileTestFactory();
            int taskId;
            using (var db = factory.CreateDbContext())
            {
                var feature = new Feature { Name = "Work", Project = new Project { Name = "Decisions" } };
                var task = new TaskItem { Name = "Card", Feature = feature };
                db.Tasks.Add(task);
                db.SaveChanges();
                taskId = task.Id;
            }
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var store = new OrchestratorDecisionStore(factory, clock, NullLogger<OrchestratorDecisionStore>.Instance);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(store);
            var app = builder.Build();
            app.MapOrchestratorDecisionEndpoints();
            await app.StartAsync();
            return new DecisionHost(app, new HttpClient { BaseAddress = new Uri(app.Urls.Single()) }, factory, store, clock, taskId);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            Factory.Dispose();
        }
    }
}
