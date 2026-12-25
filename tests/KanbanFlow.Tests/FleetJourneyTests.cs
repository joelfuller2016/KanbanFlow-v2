using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetJourneyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 14, 0, 0, TimeSpan.Zero);
    private const string Plan = "abcdef01-234";

    private static TaskItem Card(int id, WorkStatus status = WorkStatus.Todo) => new()
    {
        Id = id, FeatureId = 9, Name = $"Card {id}", Status = status, StoryPoints = 3,
        Impact = "People can track their changes.", Plan = "Check the board against AC-1.",
        AcceptanceCriteria = [new() { Text = "The status is visible." }]
    };

    private static Project Board(params TaskItem[] cards) => new()
    {
        Id = 73, Name = "Customer portal",
        Features = [new() { Name = "Accounts", Id = 9, ProjectId = 73, Tasks = [.. cards] }]
    };

    private static TeamSnapshot Feed(string state, bool? staged = null) =>
        new(73, Now, true, true, Plan, state, state == "running" ? 1 : null,
            new Dictionary<int, TeamTicketInfo> { [42] = new(42, "T1", "codex") }, [], [])
        {
            Staged = staged, BoardAt = Now, ProjectedAt = Now
        };

    private static FleetJourney For(Project? board, TeamSnapshot? feed = null) =>
        FleetJourney.Build(board, snapshot: feed, now: Now);

    [Fact]
    public void ANewIdeaAndAnEmptyProjectHaveDifferentFirstActions()
    {
        Assert.Equal(1, For(null).Step);
        Assert.Equal(1, For(new Project { Name = "Unsaved" }).Step);
        var empty = For(Board());
        Assert.Equal(2, empty.Step);
        Assert.False(empty.Complete);
        Assert.Null(empty.Next);
        var backlog = For(Board(Card(1, WorkStatus.Backlog)));
        Assert.Equal(2, backlog.Step);
        Assert.Equal(1, backlog.Backlog);
        Assert.Contains("To Do", backlog.Next!.Reason);
    }

    [Fact]
    public void BoardCountersAreUnfilteredAndStayInsideTheSelectedProject()
    {
        var project = Board(Card(8), Card(9, WorkStatus.Done), Card(10, WorkStatus.Backlog));
        project.Features.Add(new() { Name = "Another project", Id = 9, ProjectId = 51, Tasks = [Card(42, WorkStatus.Review)] });
        var result = For(project, Feed("running") with { ProjectId = 51 });
        Assert.Equal(3, result.Total);
        Assert.Equal(1, result.Done);
        Assert.Equal(1, result.Backlog);
        Assert.Equal(1, result.Ready);
        Assert.Equal(0, result.Review);
        Assert.Equal(3, result.Step);
        Assert.Null(result.PlanId);
        Assert.Null(result.Snapshot);
        Assert.Equal(8, result.Next!.Task.Id);
    }

    [Fact]
    public void EligibilityHonorsRealReadinessChecksAndPlanApproval()
    {
        var card = Card(1);
        var project = Board(card);
        project.ReadinessPolicy = ReadinessPolicy.EnforceWithApproval;
        var missing = For(project);
        Assert.Equal(2, missing.Step);
        Assert.Equal(1, missing.Blocked);
        Assert.Contains("approval", missing.Next!.Reason);
        card.PlanApprovedAt = Now.UtcDateTime;
        Assert.Equal(1, For(project).Ready);
        card.PlanUpdatedAt = Now.UtcDateTime.AddMinutes(1);
        Assert.Equal(0, For(project).Ready);
        project.ReadinessPolicy = ReadinessPolicy.Off;
        card.AcceptanceCriteria.Clear();
        Assert.Equal(1, For(project).Blocked);
    }

    [Fact]
    public void ADependencyInReviewOrOutsideTheBoardCannotBeSkipped()
    {
        var next = Card(2);
        var first = Card(1, WorkStatus.Review);
        var board = Board(next, first);
        next.Dependencies.Add(new() { ProjectId = 73, TaskItemId = 2, DependsOnTaskItemId = 1, DependsOnTaskItem = first });
        var pending = For(board);
        Assert.Equal(1, pending.Blocked);
        Assert.Equal(1, pending.Review);
        Assert.Equal(5, pending.Step);
        Assert.Same(first, pending.Next!.Task);
        first.Status = WorkStatus.Done;
        Assert.Equal(1, For(board).Ready);
        Assert.Equal(0, For(Board(next)).Ready);
        next.Dependencies[0].ProjectId = 51;
        Assert.Equal(0, For(board).Ready);
        next.Status = WorkStatus.Done;
        var complete = For(board);
        Assert.True(complete.Complete);
        Assert.Equal(5, complete.Step);
        Assert.Null(complete.Next);
    }

    [Theory]
    [InlineData("GSD · Codex @ Birch", true)]
    [InlineData("GSD · haiku", true)]
    [InlineData("GSD · missing", false)]
    [InlineData("GSD · codex @ bad station", false)]
    [InlineData("Support team", false)]
    public void AnOwnerIsNeitherAClaimNorAnExecutingTurn(string owner, bool supported)
    {
        var task = Card(42);
        task.Assignee = owner;
        var result = For(Board(task), Feed("draft"));
        Assert.Equal(supported, FleetJourney.IsGsdAssignee(owner));
        Assert.Equal(supported, result.Next!.Ready);
        Assert.Equal(1, result.Assigned);
        Assert.Equal(0, result.Claimed);
        Assert.Equal(0, result.InProgress);
        Assert.Equal(0, result.Recent);
        Assert.Equal(supported ? 3 : 2, result.Step);
    }

    [Fact]
    public void ClaimsRespectConfiguredExpiryAndNeverAuthorizeAnotherPickup()
    {
        var task = Card(42);
        task.ClaimedBy = "worker";
        task.ClaimedAt = Now.AddMinutes(-15).UtcDateTime;
        var claim = For(Board(task));
        Assert.Equal(1, claim.Claimed);
        Assert.Equal(0, claim.Blocked);
        Assert.Equal(0, claim.Recent);
        Assert.Equal(0, claim.Ready);
        var stale = FleetJourney.Build(Board(task), claimTtl: TimeSpan.FromMinutes(10), now: Now);
        Assert.Equal(0, stale.Claimed);
        Assert.Equal(1, stale.Blocked);
        Assert.Contains("claim", stale.Next!.Reason);
        task.Status = WorkStatus.InProgress;
        task.ClaimedAt = null;
        task.ClaimedBy = null;
        var work = For(Board(task));
        Assert.Equal(1, work.InProgress);
        Assert.Equal(0, work.Recent);
        Assert.Equal(4, work.Step);
    }

    [Fact]
    public void AVerifiedPlanOnlyAdvancesMatchingCardsAndDoesNotAutoStart()
    {
        var candidate = Card(42);
        var other = Card(2);
        other.Priority = TaskPriority.Critical;
        var board = Board(other, candidate);
        Assert.Same(other, For(board).Next!.Task);
        var staged = Feed("ready", true);
        var start = For(board, staged);
        Assert.Equal(4, start.Step);
        Assert.Equal(Plan, start.PlanId);
        Assert.Same(candidate, start.Next!.Task);
        Assert.Equal("ready", start.RunStatus);
        Assert.Equal(0, start.Recent);
        Assert.NotEqual(start.Title, For(board, Feed("ready", false)).Title);
        Assert.Equal(3, For(Board(other), staged).Step);
        Assert.Equal(3, For(board, staged with { PartialBoard = true }).Step);
        var held = new TeamTicketInfo(42, "T1") { Held = true };
        var blocked = For(board, staged with { Tickets = new Dictionary<int, TeamTicketInfo> { [42] = held } });
        Assert.Equal(1, blocked.Blocked);
        Assert.NotEqual(4, blocked.Step);
        var finish = For(board, Feed("complete"));
        Assert.Equal(5, finish.Step);
        Assert.False(finish.Complete);
    }

    [Fact]
    public void ConflictingOrOldEvidenceCannotOfferAPlan()
    {
        var feed = Feed("ready", true);
        foreach (var invalid in new[]
        {
            feed with { RunOk = false }, feed with { BoardOk = false }, feed with { PlanId = "unverified" },
            feed with { RunStatus = "running", Attempt = null }, feed with { RunStatus = "unknown" },
            feed with { PlanIssue = "Competing plans" }, feed with { At = Now.AddMinutes(-2) },
            feed with { BoardAt = Now.AddSeconds(-31) }, feed with { ProjectedAt = Now.AddSeconds(-91) }
        })
        {
            var result = For(Board(Card(42)), invalid);
            Assert.Null(result.PlanId);
            Assert.Null(result.RunStatus);
            Assert.False(result.Next!.Linked);
            Assert.Equal(3, result.Step);
        }
    }

    [Fact]
    public void ARunningPlanOnlyCountsRecentVerifiedTurns()
    {
        var card = Card(42, WorkStatus.InProgress);
        var feed = Feed("running");
        var ticket = new TeamTicketInfo(42, "T1", TurnAt: Now.AddSeconds(-4), Recent: true);
        var signal = feed with { Tickets = new Dictionary<int, TeamTicketInfo> { [42] = ticket } };
        Assert.Equal(1, For(Board(card), signal).Recent);
        Assert.Equal(0, For(Board(card), signal with { RunStatus = "paused" }).Recent);
        Assert.Equal(0, FleetJourney.Build(Board(card), snapshot: signal, now: Now.AddSeconds(26)).Recent);
        Assert.Equal(0, For(Board(Card(43)), signal).Recent);
    }

    [Theory]
    [InlineData("running")]
    [InlineData("paused")]
    public void RunLinksNeverHighlightAnUnrelatedActiveTicket(string status)
    {
        var unrelated = Card(1, WorkStatus.InProgress);
        var linked = Card(42);
        var journey = For(Board(unrelated, linked), Feed(status));
        Assert.Same(linked, journey.Next!.Task);
        Assert.Null(For(Board(unrelated), Feed(status)).Next);
    }
}
