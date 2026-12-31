using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public partial class FleetSlotEvidenceTests
{
    [Theory]
    [InlineData(false, false, "beta")]
    [InlineData(true, false, "beta")]
    [InlineData(false, true, "beta")]
    [InlineData(false, false, "feature/A")]
    public async Task Review12_Thread1_ExplicitSlotSurvivesSiblingBranchAndClippedReport(bool clipped, bool listed, string alphaBranch)
    {
        using var world = new World().Has(World.Pc("Desk", -120, listed ? [new FleetLane("beta", "working")] : []));
        await world.Preview(-60, clipped ? null : 311,
            clipped ? "clipped" : $"alpha | project 17 | Codex | PR #917 | {alphaBranch} | card #311",
            "p17 alpha PR #917", sent: !clipped, slot: "alpha");
        world.Clock.Time = At(-10);
        var beats = new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions());
        await beats.RecordAsync(new("Desk", null, null, null, 0, 1, "feature/own", 311, "reporter", false, "beta PR #922", null, LaneId: "beta"), default);

        var view = await world.See();
        var beta = Assert.Single(view.Rows(17), row => row.SlotId == "beta");
        Assert.Equal((311, 922, "feature/own"), (beta.TaskId, beta.PullNumber, beta.Branch));
        Assert.Contains(view.Rows(17), row => row.SlotId == "alpha" && row.PullNumber == 917);
        Assert.Contains(view.Listed(17), lane => lane.SlotId == "beta" && lane.TaskId == 311 && lane.PullNumber == 922);
        var board = view.Boards[17];
        Assert.Contains(board.LiveStrip, entry => entry.LaneId == "beta" && entry.TaskId == 311 && entry.Preview.FallbackText.Contains("PR #922"));
        var tile = Assert.Single(board.Columns.Single(c => c.Column == FleetBoardColumn.Building).Tiles, t => t.TaskId == 311);
        Assert.Contains("beta", tile.ChipLabel);
        if (!clipped) Assert.Contains("alpha", tile.ChipLabel);
    }

    [Theory]
    [InlineData("slot-A", false)]
    [InlineData("slot-Z", false)]
    [InlineData("slot-A", true)]
    public async Task Review12_Thread2_LaterDeliveryMovesRunnerRegardlessOfSlotSpelling(string departed, bool bothWorking)
    {
        using var world = Desk(-15, new(departed, bothWorking ? "working" : "idle"), new("slot-B", "working"));
        await world.Lease(-200, 311, departed);
        await using (var db = world.Factory.CreateDbContext())
            await db.FleetTaskLeases.ExecuteUpdateAsync(s => s.SetProperty(l => l.HeartbeatAt, At(-150)));

        const string first = "runner | project 17 | Codex | PR #917 | feature/a | card #311";
        await world.Preview(-150, 311, first, "p17 runner PR #917", true, departed);
        await world.Preview(-30, 311, first, "p17 runner PR #917", true, departed, arrives: -29);
        await world.Preview(-30, 312, "runner | project 17 | Codex | PR #922 | feature/b | card #312", "p17 runner PR #922", true, "slot-B", arrives: -28);

        var view = await world.See();
        var board = view.Boards[17];
        Assert.Equal((board.WorkingHere.Count, board.WorkingHere.Count), (board.WorkingCount, board.AgentCount));
        Assert.Equal(bothWorking ? (2, 2) : (1, 1), (board.WorkingCount, board.AgentCount));
        (string, int?)[] expected = bothWorking ? [(departed, 311), ("slot-B", 312)] : [("slot-B", 312)];
        Assert.Equal(expected.Order(), view.Rows(17).Select(row => (row.SlotId, row.TaskId)).Order());
        Assert.Equal(expected.Order(), view.Listed(17).Select(lane => (lane.SlotId, lane.TaskId)).Order());
        Assert.Equal(expected.Order(), board.LiveStrip.Select(entry => (entry.LaneId, entry.TaskId)).Order());
        Assert.Equal(expected.Select(pair => pair.Item2).Order(), board.Columns.Single(c => c.Column == FleetBoardColumn.Building)
            .Tiles.Where(t => !t.NeedsYou).Select(t => t.TaskId).Order());
    }

    [Fact]
    public async Task Review12_A04_BranchTooltipUsesOnlyTheOwningProjectsHeartbeat()
    {
        using var world = Desk(-15, new("slot-A", "working"), new("slot-B", "working"));
        await world.Lease(-500, 311, "slot-A");
        await world.Lease(-500, 322, "slot-B");
        world.Clock.Time = Now;
        var beats = new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions());
        const string branch = "feature/project29";
        await beats.RecordAsync(new("Desk", null, null, null, null, 1, branch, 322, "reporter", false, "PR #922", null, LaneId: "slot-B"), default);

        var view = await world.See();
        Assert.Null(Assert.Single(view.Rows(17)).Branch);
        Assert.Equal(branch, Assert.Single(view.Rows(29)).Branch);
    }
}
