using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanFlow.Tests;

public partial class FleetSlotEvidenceTests
{
    [Theory]
    [InlineData("heartbeat", -350, LaneRepo)]
    [InlineData("heartbeat", -245, LaneRepo)]
    [InlineData("heartbeat", -235, OtherRepo)]
    [InlineData("heartbeat", -1, OtherRepo)]
    [InlineData("idle", -235, LaneRepo)]
    [InlineData("working", -235, OtherRepo)]
    [InlineData("working", -350, LaneRepo)]
    public void Review12_Thread3_LateTerminalUsesOnlyNewerWorkingEvidence(string source, int sample, string expected)
    {
        var preview = Report37("slot-A", "alpha", 311, 7, -240) with
        {
            CardSince = At(-500), TaskIdSent = true, TaskIdAt = At(-240),
            SummaryText = "working on PR #7", TerminalTail = "own repo " + LaneRepo
        };
        var machine = source == "heartbeat"
            ? Pc37 with { SampleAt = At(sample), CurrentCardId = 311, WorktreeBranch = "slot-A", EngineStatus = "older " + OtherRepo }
            : Pc37 with { InventoryAt = At(sample), Lanes = [new("slot-A", source, OtherRepo)] };
        var view = See37(machine, [preview], [Lease37("slot-A", 311, -500)]);
        var row = Assert.Single(view.Rows);
        Assert.Equal((7, expected), (row.PullNumber, row.PullUrl));
        if (source == "heartbeat" && sample == -1)
            Assert.Equal(expected, Assert.Single(view.Lanes).Report.PullUrl);
        if (source == "idle")
        {
            Assert.DoesNotContain(OtherRepo, row.Branch ?? "");
            Assert.Equal(expected, Assert.Single(view.Lanes).Report.PullUrl);
        }
    }

    [Fact]
    public async Task Review12_A08_TeamMapTwinsDetermineTheSameCardAndRevisionForEveryReader()
    {
        using var world = new World();
        var azure = new AzureVmDiscovery(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false }, NullLogger<AzureVmDiscovery>.Instance);
        var reader = new FleetWorkPreviewStore(world.Factory, world.Clock, azure);
        await world.Preview(-100, 311);
        await world.Claim(-70, 322);
        await world.Preview(-30, null, "sample", image: Png);
        var feed = TeamMapFeed.Parse(17, null, """{"pcs":[{"name":"Desk"}],"vms":[{"name":"Desk"}]}""", Now);
        var composer = new FleetLiveComposer(new(world.Factory, world.Clock, new()), azure, world.Clock);
        var observed = await composer.OverlayAsync(feed, default);
        await using var db = world.Factory.CreateDbContext();
        var cards = await db.Tasks.Where(t => t.Feature.ProjectId == 17).ToListAsync();
        var input = await reader.BoardInputAsync(new Project { Id = 17, Name = "A" }, cards, observed.Machines, [], await reader.ListAsync(), []);
        var view = Assert.Single(FleetLaneReportSet.Apply(input).Previews);
        Assert.Equal(311, view.TaskId ?? view.HolderId);
        Assert.StartsWith("311-", view.Revision);
        Assert.Equal(view.Revision, (await reader.GetAsync("task:311"))?.Revision);
        Assert.Null(await reader.GetAsync("task:322"));
        Assert.Equal(view.Revision, (await reader.GetImageAsync(view.Key, view.Revision))?.View.Revision);
    }

    [Theory]
    [InlineData(true, true, 311)]
    [InlineData(false, false, 311)]
    [InlineData(true, false, 322)]
    public async Task Review12_A08_DirectReaderChecksInventoryBeforeTrustingABareClaim(bool available, bool twin, int expected)
    {
        using var world = new World();
        await world.Preview(-100, 311);
        await world.Claim(-70, 322);
        var output = await world.Preview(-30, null, "sample", image: Png);
        var inventory = new FleetInventory(Now, available, twin ? [new TeamMachine("Desk", true) { IsVm = true }] : []);
        var discovery = new AzureVmDiscovery(new(), NullLogger<AzureVmDiscovery>.Instance, _ => Task.FromResult(inventory));
        var reader = new FleetWorkPreviewStore(world.Factory, world.Clock, discovery);
        var selected = await reader.GetAsync(output.Key);
        Assert.Equal(expected, selected?.TaskId ?? selected?.HolderId);
        Assert.StartsWith($"{expected}-", selected?.Revision);
        Assert.Equal(selected?.Revision, (await reader.GetImageAsync($"task:{expected}"))?.View.Revision);
    }
}
