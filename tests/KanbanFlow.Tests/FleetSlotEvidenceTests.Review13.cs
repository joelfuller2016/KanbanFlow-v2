using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

/// <summary>The seven unresolved Codex threads on PR #716, each with the scenario the review named.</summary>
public partial class FleetSlotEvidenceTests
{
    [Fact]
    public async Task Review13_ALateReportDoesNotHideAnotherLanesHeartbeat()
    {
        using var world = new World().Has(World.Pc("Desk", -10, new FleetLane("codex-1", "working"), new FleetLane("codex-2", "working")));
        world.Enabled = [("pc:Desk", 17)];
        await world.Preview(-400, 311, Header("alpha", 17, 311, 917) + "\nlate", "p17 alpha PR #917", slot: "codex-1");
        await world.Beat(-10, 312, "codex-2");
        var view = await world.See();
        Assert.Contains(view.Rows(17), row => row.SlotId == "codex-2" && row.TaskId == 312);
        Assert.Contains(view.Boards[17].LiveStrip, bot => bot.TaskId == 312);
    }

    [Fact]
    public void Review13_AnOffBoardCardDoesNotBorrowAnotherRepositorysPullLink()
    {
        var now = Now;
        var preview = new FleetWorkPreviewView(1, "pc:Desk", "codex-1", 399, "terminal", "alpha PR #7",
            "alpha | codex | PR #7 | fix/a | card #399\noutput", null, null, false, now, "pc:Desk/codex-1");
        FleetBoardModel Board(int project, TaskItem[] cards, Dictionary<int, IReadOnlyList<FleetBoardLink>> links) =>
            FleetBoardComposer.Build(new FleetBoardInput(
                new Project { Id = project, Name = "Project " + project }, cards,
                [World.Pc("Desk", 0, new FleetLane("codex-1", "working"))],
                [], [preview], links, [], null, now)
            {
                CardProjects = new Dictionary<int, int> { [311] = 17, [322] = 29, [399] = 29 },
                EnabledProjects = new Dictionary<string, IReadOnlySet<int>> { ["Desk"] = new HashSet<int> { 17, 29 } }
            });

        var otherProject = Board(17,
            [new TaskItem { Id = 311, Name = "Card 311", Status = WorkStatus.InProgress, CreatedAt = now.AddDays(-1), UpdatedAt = now }],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>
            {
                [311] = [new("https://github.com/acme/repo-a/pull/7", "PR #7", "open", null)]
            });
        Assert.DoesNotContain(otherProject.LanePcs.SelectMany(pc => pc.Rows), r => r.PullUrl == "https://github.com/acme/repo-a/pull/7");
        Assert.DoesNotContain(otherProject.LiveStrip, bot => bot.Preview.FallbackText.Contains("acme/repo-a/pull/7", StringComparison.Ordinal));

        var ownProject = Board(29,
            [
                new TaskItem { Id = 322, Name = "Card 322", Status = WorkStatus.InProgress, CreatedAt = now.AddDays(-1), UpdatedAt = now },
                new TaskItem { Id = 399, Name = "Card 399", Status = WorkStatus.InProgress, CreatedAt = now.AddDays(-1), UpdatedAt = now }
            ],
            new Dictionary<int, IReadOnlyList<FleetBoardLink>>
            {
                [322] = [new("https://github.com/acme/other/pull/7", "PR #7", "open", null)]
            });
        var row = Assert.Single(ownProject.LanePcs.SelectMany(pc => pc.Rows), r => r.TaskId == 399);
        Assert.Equal(7, row.PullNumber);
        Assert.Null(row.PullUrl);
        Assert.DoesNotContain(ownProject.LiveStrip, bot => bot.Preview.FallbackText.Contains("acme/other/pull/7", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Review13_AnExplicitNoCardReportKeepsTheOlderLeaseOffTheRow()
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17)];
        await world.Lease(-200, 311);
        await world.Preview(-20, null, Header("alpha", 17, null, 917) + "\ncleared", "p17 alpha PR #917", sent: true);
        var row = Assert.Single((await world.See()).Rows(17));
        Assert.Null(row.TaskId);
        Assert.Equal(917, row.PullNumber);
        Assert.False(row.CardUnknown);
    }

    [Fact]
    public async Task Review13_ALegacyPreviewKeepsItsHeartbeatLaneContent()
    {
        using var world = new World().Has(World.Pc("Desk", -10, new FleetLane("codex-1", "working")));
        world.Enabled = [("pc:Desk", 17), ("pc:Desk", 29)];
        await world.Preview(-15, null, "legacy-marker PR #42\nplain output", "PR #42 · fix/old");
        await world.Beat(-10, 311, "codex-1");
        var view = await world.See();
        var bot = Assert.Single(view.Boards[17].LiveStrip, b => b.TaskId == 311);
        Assert.Contains("legacy-marker", bot.Preview.FallbackText);
        Assert.Contains(view.Rows(17), row => row.SlotId == "codex-1" && row.TaskId == 311);
    }

    [Fact]
    public async Task Review13_ACompensatingLeaseRenewalIsAuditedWithTheRestoredExpiry()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature
            {
                Name = "B",
                Project = new Project { Id = 29, Name = "TwentyNine" },
                Tasks = [new TaskItem { Id = 322, Name = "Card 322", Status = WorkStatus.InProgress, CreatedAt = At(-9000), UpdatedAt = At(-9000) }]
            });
            await db.SaveChangesAsync();
        }
        var clock = new TestClock { Time = At(-80) };
        var leases = new FleetLeaseStore(factory, clock, new FleetAssignmentStore(factory));
        var first = await leases.TakeAsync(322, new("pc:Desk", "codex-1", "Codex"));
        clock.Time = At(-40);
        var renewed = await leases.TakeAsync(322, new("pc:Desk", "codex-1", "Codex"));
        Assert.Equal(first.Lease, renewed.Before);
        Assert.True(await leases.UndoAsync(renewed));
        var restored = await leases.GetAsync(322);
        Assert.Equal((first.Lease.HeartbeatAt, first.Lease.ExpiresAt), (restored!.HeartbeatAt, restored.ExpiresAt));
        await using var audit = factory.CreateDbContext();
        var last = await audit.ActivityEvents.AsNoTracking()
            .Where(e => e.EntityType == "FleetTaskLease")
            .OrderBy(e => e.Id)
            .LastAsync();
        var after = System.Text.Json.JsonDocument.Parse(last.AfterJson!).RootElement;
        Assert.Equal(restored.ExpiresAt, after.GetProperty("expiresAt").GetDateTime());
        Assert.Equal(restored.HeartbeatAt, after.GetProperty("heartbeatAt").GetDateTime());
    }

    [Fact]
    public async Task Review13_AStopAfterAConfirmingHeartbeatEndsTheReportedRun()
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17)];
        await world.Preview(-120, 311, Header("alpha", 17, 311, 917) + "\nrunning", "p17 alpha PR #917");
        await world.Beat(-90, 311);
        await world.Beat(-60, null, codex: 0, status: "idle");
        var view = await world.See();
        Assert.DoesNotContain(view.Rows(17), row => row.SlotId == "codex-1" && row.Light == FleetLaneLight.Running);
        Assert.DoesNotContain(view.Boards[17].LiveStrip, bot => bot.LaneId == "codex-1" && !bot.Quiet);
        Assert.DoesNotContain("running", view.Text(17));
    }
}
