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

public sealed class GsdTicketTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 13, 20, 0, TimeSpan.Zero);
    private const string Plan = "aaaaaaaa-bbb";

    private static TaskItem Card() => new()
    {
        Id = 42, Name = "Project scoped ticket", Status = WorkStatus.Todo,
        Feature = new Feature { Name = "Support module", ProjectId = 73 }
    };

    private static TeamSnapshot Snapshot(TeamTicketInfo ticket) =>
        new(73, Now, true, true, Plan, "running", 3,
            new Dictionary<int, TeamTicketInfo> { [ticket.TaskId] = ticket }, [], []);

    private static async Task<IDocument> RenderAsync(TaskItem item, TeamSnapshot snapshot, bool compact = false, bool actionOnly = false)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        RenderFragment body = builder =>
        {
            builder.OpenComponent<TeamTicket>(0);
            builder.AddAttribute(1, nameof(TeamTicket.Item), item);
            builder.AddAttribute(2, nameof(TeamTicket.Compact), compact);
            builder.AddAttribute(3, nameof(TeamTicket.ActionOnly), actionOnly);
            builder.CloseComponent();
        };
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Value"] = TeamMapState.Next(null, snapshot), ["ChildContent"] = body
        });
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<CascadingValue<TeamMapState>>(parameters);
            return rendered.ToHtmlString();
        });
        return new HtmlParser().ParseDocument(html);
    }

    [Fact]
    public async Task RunActionRequiresAVerifiedPlanAndMatchingTicketAndProject()
    {
        var snapshot = Snapshot(new(42, "T1"));
        var doc = await RenderAsync(Card(), snapshot, actionOnly: true);
        Assert.Equal(GsdLinks.Launch(Plan), Assert.Single(doc.QuerySelectorAll("a")).GetAttribute("href"));
        foreach (var other in new[] { snapshot with { RunOk = false }, snapshot with { ProjectId = 51 }, Snapshot(new(80, "T9")) })
        {
            var scoped = await RenderAsync(Card(), other, actionOnly: true);
            Assert.Empty(scoped.QuerySelectorAll("a"));
        }
    }

    [Theory]
    [InlineData("GSD · Codex @ Dell", false)]
    [InlineData("GSD · sonnet", false)]
    [InlineData("GSD · bad-model", true)]
    [InlineData("GSD · codex @ bad station", true)]
    [InlineData("SUPPORT_MODULES", false)]
    public async Task BoardOnlyProjectHasScopedLinksAndFlagsOnlyUnsupportedGsdPins(string owner, bool warning)
    {
        var card = Card();
        card.Assignee = owner;
        var snapshot = Snapshot(new(42, "T1")) with
        {
            RunOk = false, PlanId = null, PlanIssue = "No verified plan", RunStatus = "stale"
        };
        var doc = await RenderAsync(card, snapshot);
        Assert.Equal(warning, doc.QuerySelector("[data-testid='task-model-warning-42']") != null);
        Assert.Contains("Board only", doc.Body!.TextContent);
        Assert.Contains(owner, doc.Body!.TextContent);
        Assert.Contains(doc.QuerySelectorAll("a"), a => a.GetAttribute("href") == GsdLinks.Import(73));
        Assert.DoesNotContain(doc.QuerySelectorAll("a"), a => a.GetAttribute("href") == GsdLinks.Launch(Plan));
    }

    [Fact]
    public async Task DraftShowsPlannedRolesAndUsesOnlyThisProjectsLinks()
    {
        var draft = Snapshot(new(42, "T1", "codex", "opus")) with { RunStatus = "draft", Attempt = null };
        var doc = await RenderAsync(Card(), draft);
        var content = doc.Body!.TextContent;
        Assert.Contains("Draft plan", content);
        Assert.Contains("Planned worker", content);
        Assert.Contains("codex", content);
        Assert.Contains("opus", content);
        Assert.Contains("No verified model", content);
        Assert.Contains("No PC observed", content);
        Assert.Contains("before approving", content);
        var links = doc.QuerySelectorAll("a").Select(a => a.GetAttribute("href")).ToList();
        Assert.Contains(GsdLinks.Manager(Plan), links);
        Assert.Contains(GsdLinks.RunMap(Plan), links);
        Assert.Contains(GsdLinks.Fleet(73, 42), links);
        Assert.DoesNotContain(links, href => href?.Contains("project=51", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisplaysTheObservedReviewerAndTurnTimeInsteadOfTheNewestBoardEvent(bool compact)
    {
        var snapshot = Snapshot(new TeamTicketInfo(42, "T1", "codex", "opus", "Birch", "review",
            "running", Now.AddSeconds(-15), true) { ObservedModel = "opus" }) with
        {
            Events = [new("board:16", 42, Now, "board", "Claimed")]
        };
        var doc = await RenderAsync(Card(), snapshot, compact);
        var text = doc.Body!.TextContent;
        Assert.Contains("Recent turn", text);
        Assert.Contains("opus", text);
        Assert.Contains("Birch", text);
        Assert.Contains("review", text);
        Assert.Contains("13:19", doc.QuerySelector("time")!.TextContent);
        if (compact) Assert.DoesNotContain("codex", text);
    }

    [Fact]
    public async Task StaleFeedDoesNotShowPriorMachineOrPlanLinks()
    {
        var snapshot = Snapshot(new(42, "T1", "codex", "opus", "OldPC")) with { RunOk = false, RunStatus = "stale" };
        var doc = await RenderAsync(Card(), snapshot);
        Assert.Contains("Activity unknown", doc.Body!.TextContent);
        Assert.DoesNotContain("OldPC", doc.Body!.TextContent);
        Assert.Equal(GsdLinks.Fleet(73, 42), Assert.Single(doc.QuerySelectorAll("a")).GetAttribute("href"));
        var otherProject = await RenderAsync(Card(), snapshot with { ProjectId = 51 });
        Assert.Empty(otherProject.QuerySelectorAll(".tm-ticket"));
    }

    [Fact]
    public async Task DistinguishesStaleClaimsUnclaimedProgressAndUnfinishedDependencies()
    {
        var card = Card();
        card.ClaimedBy = "Preserved worker";
        card.ClaimedAt = Now.UtcDateTime.AddDays(-2);
        var snapshot = Snapshot(new(42, "T1"));
        var stale = await RenderAsync(card, snapshot);
        Assert.Contains("Stale claim", stale.Body!.TextContent);
        Assert.Contains("expired", stale.QuerySelector(".tm-next")!.TextContent);
        card.ClaimedBy = null;
        card.ClaimedAt = null;
        card.Status = WorkStatus.InProgress;
        var unclaimed = await RenderAsync(card, snapshot);
        Assert.Contains("In Progress without a claim", unclaimed.Body!.TextContent);
        card.Dependencies.Add(new TaskDependency { DependsOnTaskItemId = 4 });
        card.Dependencies.Add(new TaskDependency
        {
            DependsOnTaskItemId = 10,
            DependsOnTaskItem = new TaskItem { Id = 10, Name = "Closed", Status = WorkStatus.Done }
        });
        var blocked = await RenderAsync(card, snapshot);
        Assert.Contains("Waiting on #4", blocked.Body!.TextContent);
        Assert.DoesNotContain("#10", blocked.Body!.TextContent);
    }

    [Fact]
    public async Task AnUnlinkedTicketNeverInheritsAnotherTicketsModelOrStation()
    {
        var snapshot = Snapshot(new(70, "T3", "other-model", "other-reviewer", "OtherPC"));
        var doc = await RenderAsync(Card(), snapshot);
        Assert.Contains("No linked task", doc.Body!.TextContent);
        Assert.DoesNotContain("OtherPC", doc.Body!.TextContent);
        Assert.DoesNotContain("other-model", doc.Body!.TextContent);
        Assert.Contains("No PC observed", doc.Body!.TextContent);
    }
}
