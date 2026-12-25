using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class StationMapTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly TeamMachine Dell = new("Dell", true)
    {
        SampleAt = Now, Cores = 4, Threads = 8, RamGb = 48, FreeGb = 35.1, DiskGb = 36.9
    };

    private static TaskItem Card(int id) => new()
    {
        Id = id, Name = $"Change {id}", Status = WorkStatus.InProgress,
        Feature = new Feature { Name = "Console", ProjectId = 51 }
    };

    private static TeamSnapshot Frame(TeamMachine[] machines, params TeamTicketInfo[] tickets) =>
        new(51, Now, true, true, "aaaaaaaa-bbb", "running", 3,
            tickets.ToDictionary(t => t.TaskId), machines, []) { BoardEventsOk = true };

    private static async Task<IDocument> Render(TeamSnapshot? snapshot, TaskItem[] cards, int projectId = 51)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        RenderFragment child = b =>
        {
            b.OpenComponent<StationMap>(0);
            b.AddAttribute(1, nameof(StationMap.ProjectId), projectId);
            b.AddAttribute(2, nameof(StationMap.Tasks), cards);
            b.CloseComponent();
        };
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = await renderer.RenderComponentAsync<CascadingValue<TeamMapState>>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Value"] = snapshot is null ? null : TeamMapState.Next(null, snapshot),
                    ["ChildContent"] = child
                }));
            return result.ToHtmlString();
        });
        return new HtmlParser().ParseDocument(html);
    }

    [Fact]
    public async Task ObservedTaskHasOneParentAndClaimTextCannotMoveIt()
    {
        var cards = new[] { Card(81), Card(82) };
        cards[0].ClaimedBy = "Other";
        cards[0].Name = "Verify <unsafe>";
        cards[1].Assignee = cards[1].ClaimedBy = "Dell";
        var feed = Frame([Dell, new("Other", true) { SampleAt = Now }],
            new(81, "T1", "codex", "opus", "dELL", "implement", "running", Now, true),
            new(82, "T2", "codex", "opus"),
            new(99, "T3", "codex", "opus", "Dell", "implement", "running", Now, true));
        var doc = await Render(feed, cards);
        var root = Assert.Single(doc.QuerySelectorAll("[data-testid='station-map']"));
        var child = Assert.Single(root.QuerySelectorAll("[data-testid='station-task-81']"));
        Assert.NotNull(root.QuerySelector("[data-testid='station-node-pc:Dell'] [data-testid='station-task-81']"));
        Assert.Null(child.QuerySelector("unsafe"));
        Assert.Null(root.QuerySelector("[data-testid^='station-node-pc:'] [data-testid='station-task-82']"));
        Assert.Null(root.QuerySelector("[data-testid='station-task-99']"));
    }

    [Theory]
    [InlineData("running", true, "green")]
    [InlineData("running", false, "yellow")]
    [InlineData("failed", false, "red")]
    [InlineData("stopped", false, "red")]
    public async Task TaskLightReflectsItsOwnTurn(string state, bool recent, string color)
    {
        var turn = new TeamTicketInfo(81, "T1", "codex", "opus", "Dell", "implement",
            state, recent ? Now : Now.AddMinutes(-3), recent);
        var doc = await Render(Frame([Dell], turn), [Card(81)]);
        var child = Assert.Single(doc.QuerySelectorAll("[data-testid='station-task-81']"));
        Assert.NotNull(child.QuerySelector(".signal." + color));
        if (!recent) Assert.Null(child.QuerySelector(".signal.green"));
    }

    [Fact]
    public async Task ReviewSubnodeUsesOnlyTheObservedModel()
    {
        var turn = new TeamTicketInfo(81, "T1", "codex", "planned-reviewer", "Dell", "review",
            "running", Now, true) { ObservedModel = "opus" };
        var doc = await Render(Frame([Dell], turn), [Card(81)]);
        var child = Assert.Single(doc.QuerySelectorAll("[data-testid='station-task-81']"));
        Assert.Contains("Recent turn · review · opus", child.TextContent);
        Assert.DoesNotContain("codex", child.TextContent);
        Assert.DoesNotContain("planned-reviewer", child.TextContent);
    }

    [Fact]
    public async Task SameNamedPcAndVmKeepSeparateLanes()
    {
        var pc = Dell with { Lanes = [new("PC-lane", "idle")] };
        var vm = new TeamMachine("Dell", null)
        {
            IsVm = true, Power = "running", SampleAt = Now, Lanes = [new("Slot 1", "working", "PR #87")]
        };
        var doc = await Render(Frame([pc, vm]), []);
        var computer = Assert.Single(doc.QuerySelectorAll("[data-testid='station-node-pc:Dell']"));
        var guest = Assert.Single(doc.QuerySelectorAll("[data-testid='station-node-vm:Dell']"));
        Assert.NotNull(computer.QuerySelector("[data-testid='team-pc-Dell']"));
        Assert.NotNull(guest.QuerySelector("[data-testid='team-vm-Dell']"));
        var lane = Assert.Single(computer.QuerySelectorAll("[data-testid='station-lane']"));
        var slot = Assert.Single(guest.QuerySelectorAll("[data-testid='station-lane']"));
        Assert.Contains("PC-lane", lane.TextContent);
        Assert.Contains("Slot 1", slot.TextContent);
        Assert.DoesNotContain("PC-lane", guest.TextContent);
        Assert.DoesNotContain("Slot 1", computer.TextContent);
    }

    [Fact]
    public async Task OfflinePcIsRedWithoutInventedChildren()
    {
        var doc = await Render(Frame([new("Dell", false) { SampleAt = Now }]), [Card(81)]);
        var computer = Assert.Single(doc.QuerySelectorAll("[data-testid='station-node-pc:Dell']"));
        Assert.NotNull(computer.QuerySelector(".signal.red"));
        Assert.Null(computer.QuerySelector("[data-testid='station-lane'],[data-testid='station-task-81']"));
    }

    [Fact]
    public async Task NoSnapshotDoesNotInventAComputerAndOtherProjectsNeverRenderThisInventory()
    {
        var empty = await Render(null, [Card(81)]);
        Assert.Null(empty.QuerySelector("[data-testid^='station-node-']"));
        var other = await Render(Frame([Dell]), [Card(81)], 52);
        Assert.Null(other.QuerySelector("[data-testid='station-map']"));
        Assert.DoesNotContain("Dell", other.Body!.TextContent);
    }

    [Fact]
    public void HardwareLimitsAndCurrentHeadroomAreIndependent()
    {
        var gaming = new TeamMachine("GamingPC", true)
        {
            SampleAt = Now, Cores = 24, Threads = 32, RamGb = 32, FreeGb = 4.7, DiskGb = 244,
            Roster = 6, CodexRuns = 3
        };
        Assert.Equal(4, StationLogic.Estimate(Dell, 0));
        Assert.Equal(0, StationLogic.Estimate(gaming, 0));
        Assert.Equal(2, StationLogic.Estimate(gaming, 2));
        Assert.Equal(7, StationLogic.Estimate(gaming with { FreeGb = 32 }, 6));
        Assert.Equal(1, StationLogic.Estimate(Dell with { Threads = 3 }, 0));
        Assert.Equal(1, StationLogic.Estimate(Dell with { DiskGb = 19.9 }, 0));
        Assert.Equal(0, StationLogic.Estimate(Dell with { FreeGb = 3 }, 0));
        Assert.Equal(32, StationLogic.Estimate(Dell with
            { Cores = 64, Threads = 128, RamGb = 512, FreeGb = 480, DiskGb = 500 }, 0));
    }

    [Fact]
    public void InsufficientEvidenceCannotBecomeASlotRecommendation()
    {
        foreach (var machine in new[]
        {
            Dell with { Reachable = false }, Dell with { Reachable = null },
            Dell with { IsVm = true, Power = "running" }, Dell with { Cores = null },
            Dell with { Threads = null }, Dell with { FreeGb = null },
            Dell with { RamGb = null }, Dell with { DiskGb = null }
        })
            Assert.Null(StationLogic.Estimate(machine, 0));
    }
}
