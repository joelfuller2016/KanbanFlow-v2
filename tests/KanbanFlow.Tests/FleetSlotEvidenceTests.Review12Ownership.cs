using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public partial class FleetSlotEvidenceTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task Review12_Thread5_A05_AHandoverAfterOutputCannotChangeItsOwner(bool stated, int delay)
    {
        using var world = new World();
        await Post(world, -100, 311, null, "codex-1", 1, 0);
        var capture = await world.Preview(-50, stated ? 311 : null, "sample", image: Png);
        await Post(world, -50 + delay, 322, null, "codex-1", 1, 0);
        Assert.Equal("sample", await OutputOf(world, 311));
        await world.Preview(-20, null, "sibling", slot: "codex-2");
        var settled = await world.Stored();
        Assert.Equal(311, settled.TaskId ?? settled.HolderId);
        Assert.Equal(capture.Revision, settled.Revision);
        Assert.NotNull(await world.Store.GetImageAsync("task:311", capture.Revision));
        Assert.Null(await world.Store.GetImageAsync("task:322", capture.Revision));
        // The slot stays parked while its history ages out. Later replays still need its capture boundary.
        await world.Preview(1860, null, "prune", slot: "codex-2");
        await world.Preview(1861, null, "replay", slot: "codex-2");
        Assert.Equal(capture.Revision, (await world.Stored()).Revision);
    }

    [Theory]
    [InlineData("claude-1", 312)]
    [InlineData(null, 312)]
    [InlineData("claude-1", null)]
    [InlineData(null, null)]
    public async Task Review12_Thread5_A06_MeasuredZeroStopsCodexAlongsideWorkingClaude(string? lane, int? card)
    {
        using var world = new World();
        world.Enabled = [("pc:Desk", 17), ("pc:Desk", 29)];
        await world.Preview(-130, 311, Header("alpha", 17, 311, 917));
        await Post(world, -120, 311, "feat/a", "codex-1", 1, 0);
        await world.Preview(-100, 312, Header("beta", 17, 312, 924, "claude"), slot: "claude-1");
        await Post(world, -90, card, "feat/b", lane, 0, 1);
        await world.Preview(-30, null, "after stop PR #922", "p29 gamma PR #922");
        var settled = await world.Stored();
        Assert.Null(settled.HolderId ?? settled.TaskId);
        var view = await world.See();
        Assert.DoesNotContain("after stop", view.Text(17));
        Assert.Contains("after stop", view.Text(29));
        Assert.Equal((null, 922), (view.Listed(29).Single().TaskId, view.Listed(29).Single().PullNumber));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review12_Thread5_A18_RestartAllowsTheNextSoleWorkerHandover(bool stoppedBeforeRestart)
    {
        using var world = new World();
        await world.Preview(-130, 311, Header("alpha", 17, 311, 917));
        await Post(world, -120, 311, "feat/a", "codex-1", 1, 0);
        if (stoppedBeforeRestart) await Post(world, -110, null, null, "codex-1", 0, 0);
        await Post(world, -100, 312, null, "codex-1", 1, 0);
        await Post(world, -80, 322, null, null, 1, 0);
        await Post(world, -70, 312, "feat/b", "claude-1", null, 1);
        await world.Preview(-30, null, "after restart PR #922");
        var settled = await world.Stored();
        Assert.Equal(322, settled.TaskId ?? settled.HolderId);
        var view = await world.See();
        Assert.DoesNotContain("after restart", view.Text(17));
        Assert.Contains("after restart", view.Text(29));
    }

    [Theory]
    [InlineData("codex-1")]
    [InlineData("gamma")]
    public async Task Review12_Thread5_A19_PhysicalAddressWinsAgainstADisplayAlias(string alias)
    {
        using var world = new World();
        await world.Preview(-120, 311, Header(alias, 17, 311, 917), slot: "codex-2");
        await Post(world, -80, 322, "feat/b", "codex-1", 2, 0);
        await world.Preview(-35, null, "continuation PR #917", slot: "codex-2");
        var settled = await world.Stored("codex-2");
        Assert.Equal(311, settled.TaskId ?? settled.HolderId);
        var view = await world.See();
        Assert.Contains("continuation", view.Text(17));
        Assert.DoesNotContain("continuation", view.Text(29));
        Assert.Equal([("codex-2", (int?)311, (int?)917)], view.Listed(17).Select(r => (r.SlotId, r.TaskId, r.PullNumber)));
        Assert.Equal([("codex-1", (int?)322, (int?)null)], view.Listed(29).Select(r => (r.SlotId, r.TaskId, r.PullNumber)));
    }

    [Theory]
    [InlineData(322)]
    [InlineData(null)]
    public async Task Review12_A07_SpellingMergeCompletesOlderEvidenceBeforeRemovingItsSource(int? card)
    {
        using var world = new World();
        await using var db = world.Factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE FleetWorkPreviews");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE FleetWorkPreviews (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, MachineId TEXT NOT NULL, LaneId TEXT NOT NULL, TaskId INTEGER NULL,
                TaskIdSent INTEGER NOT NULL DEFAULT 0, TaskIdAt TEXT NULL, Kind TEXT NOT NULL, SummaryText TEXT NULL,
                TerminalTail TEXT NULL, DiffSummary TEXT NULL, ContentType TEXT NULL, ImageBytes BLOB NULL,
                CapturedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL)
            """);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO FleetWorkPreviews (MachineId,LaneId,Kind,TerminalTail,CapturedAt,UpdatedAt)
            VALUES ('pc:Desk','slot','terminal',{0},{1},{1}),('pc:Desk','SLOT','terminal','continuation',{2},{2})
            """, Header("alpha", 29, card, 922), At(-70), At(-30));
        db.Add(new FleetSlotEvent { Kind = "heartbeat", MachineId = "pc:Desk", LaneId = "slot", TaskId = 311, At = At(-120), ReceivedAt = At(-120), ReportedAt = At(-120) });
        db.Add(new FleetSlotEvent { Kind = "preview", MachineId = "pc:Desk", LaneId = "slot", At = At(-70), ReceivedAt = At(-70), ReportedAt = At(-70) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        for (var start = 0; start < 2; start++)
        {
            FleetWorkPreviewSchema.EnsureSchema(db);
            var header = Assert.Single(await db.FleetSlotEvents.AsNoTracking().Where(e => e.HeaderSent).ToListAsync());
            Assert.Equal((card, 29), (header.HeaderTaskId, header.ProjectId));
            var settled = await world.Stored("slot");
            Assert.Equal(card, settled.TaskId ?? settled.HolderId);
            Assert.Equal("continuation", settled.TerminalTail);
            Assert.Null(await OutputOf(world, 311));
        }
    }

    [Fact]
    public async Task Review12_A20_TwinResolutionValidatesTheFallbackBeforeSelectingIt()
    {
        using var world = new World();
        await world.Preview(-150, 311, "original");
        await world.Claim(-60, 322);
        await world.Preview(-40, null, "continuation PR #922");
        var registry = new FleetAssignmentStore(world.Factory);
        foreach (var id in new[] { "pc:Desk", "vm:Desk" }) await registry.HeartbeatAsync(new(id, "Desk"));
        Assert.Equal(311, (await world.Stored()).TaskId);
        await using var db = world.Factory.CreateDbContext();
        await db.Tasks.Where(t => t.Id == 311).ExecuteDeleteAsync();
        var settled = await world.Stored();
        Assert.Null(settled.TaskId ?? settled.HolderId);
        Assert.False(settled.CardCleared);
        Assert.Null(await OutputOf(world, 311));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(311)]
    public async Task Review12_A09_ImageRevisionUsesTheValidatedCard(int? transportCard)
    {
        using var world = new World();
        var image = await world.Preview(-30, transportCard, Header("alpha", 17, 311, 917), image: Png);
        await using var db = world.Factory.CreateDbContext();
        await db.Tasks.Where(t => t.Id == 311).ExecuteDeleteAsync();
        var settled = await world.Stored();
        Assert.Null(settled.TaskId ?? settled.HolderId);
        Assert.NotEqual(image.Revision, settled.Revision);
        Assert.Null(await world.Store.GetImageAsync(settled.Key, image.Revision));
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(-30)]
    public async Task Review12_B07_ConcurrentSlotCapturesChooseTheLastArrival(int secondArrival)
    {
        using var world = new World();
        await world.Preview(-30, 311, "first", slot: "codex-1");
        await world.Preview(-30, 311, "second", slot: "codex-2", arrives: secondArrival);
        Assert.Equal("second", await OutputOf(world, 311));
    }
}
