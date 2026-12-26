using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public sealed class FleetCoordinationStoreTests
{
    [Fact]
    public async Task MemoryNotesRoundTripSupersedeAndStayProjectScoped()
    {
        using var db = new SqliteTestFactory();
        SeedProject(db, 51, "Roadmap");
        SeedProject(db, 73, "Portal");
        var store = new FleetProjectMemoryStore(db);

        var first = await store.CreateAsync(51, new("API base", "Use /api", AgentName: "claude-1", Provider: "Claude", Tags: "api"));
        Assert.Equal(51, first.ProjectId);
        Assert.Equal("claude-1", first.Author);
        Assert.Equal("Claude", first.Provider);

        var replacement = await store.CreateAsync(51, new("API base", "Use /api/v2", "codex-1", Provider: "Codex", SupersedesId: first.Id));
        var current = await store.ListAsync(51);
        Assert.Single(current);
        Assert.Equal(replacement.Id, current[0].Id);
        var history = await store.ListAsync(51, includeSuperseded: true);
        Assert.Equal(2, history.Count);
        Assert.Contains(history, n => n.Id == first.Id && n.SupersededById == replacement.Id);

        await store.CreateAsync(73, new("Portal note", "Keep portal tokens local", "gsd"));
        Assert.Single(await store.ListAsync(73));
        Assert.DoesNotContain(await store.ListAsync(51), n => n.ProjectId == 73);

        await store.DeleteAsync(51, replacement.Id, "codex-1");
        Assert.Empty(await store.ListAsync(51));
    }

    [Fact]
    public async Task MemoryCreatePreservesMarkdownAndRejectsInvalidSupersessionWithoutWriting()
    {
        using var db = new SqliteTestFactory();
        SeedProject(db, 51, "Roadmap");
        SeedProject(db, 73, "Portal");
        var store = new FleetProjectMemoryStore(db);
        const string authored = "    indented fence\nUse /api";

        var note = await store.CreateAsync(51, new("API base", authored, AgentName: "claude-1"));
        Assert.Equal(authored, note.Content);

        var other = await store.CreateAsync(73, new("Portal note", "Keep portal tokens local", "gsd"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            store.CreateAsync(51, new("Bad supersede", "Should not persist", "codex-1", SupersedesId: other.Id)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            store.CreateAsync(51, new("Missing", "Should not persist", "codex-1", SupersedesId: 999)));

        var current = await store.ListAsync(51);
        Assert.Single(current);
        Assert.Equal(note.Id, current[0].Id);
    }

    [Fact]
    public async Task HandoffLogRecordsStructuredFieldsAndLinksGitHubUrls()
    {
        using var db = new SqliteTestFactory();
        var taskId = SeedTask(db, 51, "Ship leases");
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-handoff-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        try
        {
            var store = new FleetHandoffStore(db, new TaskResourceService(db, new TaskAttachmentStorage(attachments)), new TaskService(db));
            var saved = await store.CreateAsync(taskId, new(
                "pc:Birch", "claude-1", "Claude", "Lease store is in place.",
                "Codex should add MCP coverage.", "cursor/fleet-shared-memory-leases-7868",
                "https://github.com/joelfuller2016/KanbanFlow-v2/pull/703",
                "https://github.com/joelfuller2016/KanbanFlow-v2/issues/700",
                "handoff"));

            Assert.Equal(taskId, saved.TaskId);
            Assert.Equal("pc:Birch", saved.MachineId);
            var listed = await store.ListAsync(taskId);
            Assert.Single(listed);
            Assert.Equal("Codex should add MCP coverage.", listed[0].NextStep);

            using var context = db.CreateDbContext();
            Assert.Contains(context.TaskAttachments, a => a.TaskItemId == taskId && a.SourceUrl.Contains("/pull/703"));
            Assert.Contains(context.TaskAttachments, a => a.TaskItemId == taskId && a.SourceUrl.Contains("/issues/700"));
            Assert.Contains(context.TaskComments, c => c.TaskItemId == taskId && c.Type == CommentType.Handoff
                && c.Text.Contains("Lease store is in place."));
            Assert.Contains(context.ActivityEvents, e => e.EntityType == nameof(FleetTaskHandoff)
                && e.TaskId == taskId && e.ProjectId == 51);
        }
        finally
        {
            try { Directory.Delete(attachments, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task LeaseAcquireConflictHeartbeatExpiryAndRateLimitFailover()
    {
        using var db = new SqliteFileTestFactory();
        var taskId = SeedTask(db, 51, "Exclusive card");
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-26T00:00:00Z"));
        var store = new FleetLeaseStore(db, clock, new FleetAssignmentStore(db));

        var held = await store.AcquireAsync(taskId, new("pc:Birch", "claude-1", "Claude", 15));
        Assert.Equal("claude-1", held.LaneId);
        Assert.Equal(clock.Now.UtcDateTime.AddSeconds(15), held.ExpiresAt);

        var conflict = await Assert.ThrowsAsync<FleetLeaseConflictException>(() =>
            store.AcquireAsync(taskId, new("pc:Cedar", "codex-1", "Codex", 15)));
        Assert.Equal("pc:Birch", conflict.Holder.MachineId);

        clock.Now = clock.Now.AddSeconds(5);
        var beat = await store.HeartbeatAsync(taskId, new("pc:Birch", "claude-1"));
        Assert.False(beat.Released);
        Assert.Equal(clock.Now.UtcDateTime.AddSeconds(15), beat.Lease!.ExpiresAt);
        using (var context = db.CreateDbContext())
        {
            Assert.Contains(context.ActivityEvents, e => e.EntityType == nameof(FleetTaskLease)
                && e.TaskId == taskId && e.ProjectId == 51);
        }

        var released = await store.HeartbeatAsync(taskId, new("pc:Birch", "claude-1", RateLimited: true));
        Assert.True(released.Released);
        Assert.Null(await store.GetAsync(taskId));

        var taken = await store.AcquireAsync(taskId, new("pc:Cedar", "codex-1", "Codex", 15));
        Assert.Equal("codex-1", taken.LaneId);

        clock.Now = clock.Now.AddSeconds(16);
        var failover = await store.AcquireAsync(taskId, new("vm:gsd-1", "gsd-a", "GSD", 30));
        Assert.Equal("gsd-a", failover.LaneId);
        Assert.Single(await store.ListActiveAsync());

        await store.ReleaseAsync(taskId, new("vm:gsd-1", "gsd-a"));
        Assert.Null(await store.GetAsync(taskId));
    }

    [Fact]
    public async Task LeaseExpiryDoesNotDeleteALeaseRenewedAfterItLookedStale()
    {
        using var db = new SqliteFileTestFactory();
        var taskId = SeedTask(db, 51, "Renewed card");
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-26T00:00:00Z"));
        var store = new FleetLeaseStore(db, clock, new FleetAssignmentStore(db));

        await store.AcquireAsync(taskId, new("pc:Birch", "claude-1", "Claude", 15));
        clock.Now = clock.Now.AddSeconds(16);
        using (var context = db.CreateDbContext())
        {
            var lease = Assert.Single(context.FleetTaskLeases);
            lease.ExpiresAt = clock.Now.UtcDateTime.AddSeconds(30);
            lease.HeartbeatAt = clock.Now.UtcDateTime;
            context.SaveChanges();
        }

        var live = await store.GetAsync(taskId);
        Assert.NotNull(live);
        Assert.Equal("claude-1", live.LaneId);
    }

    private static void SeedProject(SqliteTestFactory db, int id, string name)
    {
        using var context = db.CreateDbContext();
        context.Projects.Add(new Project { Id = id, Name = name });
        context.SaveChanges();
    }

    private static int SeedTask(IDbContextFactory<AppDbContext> db, int projectId, string name)
    {
        using var context = db.CreateDbContext();
        var feature = new Feature { Name = "Work", Project = new Project { Id = projectId, Name = "Roadmap" } };
        var task = new TaskItem { Name = name, Feature = feature };
        context.Tasks.Add(task);
        context.SaveChanges();
        return task.Id;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
