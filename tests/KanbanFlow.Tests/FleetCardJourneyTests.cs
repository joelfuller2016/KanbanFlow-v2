using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetCardJourneyTests
{
    [Fact]
    public async Task ProjectSnapshot_SharesOneReadAndKeepsMissingEvidenceNullable()
    {
        using var factory = new SqliteTestFactory();
        await using var db = factory.CreateDbContext();
        var project = new Project { Name = "Journey" };
        var feature = new Feature { Name = "Cards", Project = project };
        var card = new TaskItem { Name = "QA", Feature = feature };
        var idle = new TaskItem { Name = "Idle", Feature = feature };
        db.Tasks.AddRange(card, idle);
        await db.SaveChangesAsync();
        db.FleetCardPipelines.Add(new()
        {
            TaskId = card.Id, ProjectId = project.Id, Stage = "qa", ReviewVerdict = "approved", QaPassed = false
        });
        db.FleetTaskHandoffs.Add(new()
        {
            TaskId = card.Id, AgentName = "builder", Summary = "Ready", Packet = true,
            PrUrl = "https://github.com/example/project/pull/1"
        });
        await db.SaveChangesAsync();

        var snapshot = await FleetJourneyEvidence.ForProjectAsync(project, factory);
        Assert.Same(snapshot, await FleetJourneyEvidence.ForProjectAsync(project, factory));
        Assert.True(snapshot[card.Id].HasPr);
        Assert.False(snapshot[card.Id].QaPassed);
        Assert.Equal("approved", snapshot[card.Id].ReviewVerdict);
        Assert.Null(snapshot[idle.Id].QaPassed);
        Assert.Null(snapshot[idle.Id].LeaseExpiry);
        Assert.False(snapshot[idle.Id].HasPr);
    }

    [Theory]
    [InlineData("queued", 1, "Queued", "Fleet queued")]
    [InlineData("dispatched", 2, "Claimed", "Fleet claimed")]
    [InlineData("building", 3, "Building", "Fleet building")]
    [InlineData("building", 4, "PR opened", "PR opened")]
    [InlineData("review", 5, "Review", "Your turn: review")]
    [InlineData("qa", 6, "QA", "Fleet QA")]
    [InlineData("qa", 7, "Merged", "Merged")]
    [InlineData("deploy", 8, "Deploy approval", "Your turn: deploy")]
    [InlineData("done", 9, "Done", "Done")]
    public void Journey_ReportsStageAndOwner(string kind, int number, string name, string text)
    {
        var journey = FleetCardJourney.Map(new(WorkStatus.Todo, kind, HasQueueHistory: true,
            HasPr: number >= 4, ReviewVerdict: number > 5 ? "approved" : null,
            QaPassed: number > 6 ? true : null, Merged: number >= 7, DeployApproved: number > 8));
        var owner = number is 5 or 8;
        var state = number == 9 ? "done" : owner ? "your-turn" : "current";
        Assert.Equal(number == 9 ? "done" : owner ? "you" : "fleet", journey.Status);
        Assert.Equal(text, journey.Text);
        Assert.Equal(9, journey.Segments.Count);
        Assert.Equal(name, journey.Segments[number - 1].Name);
        Assert.Equal(state, journey.Segments[number - 1].State);
        Assert.Equal($"Stage {number} of 9: {name} - {state.Replace('-', ' ')}", journey.Label);
        Assert.All(journey.Segments.Take(number - 1), s => Assert.Equal("done", s.State));
        Assert.All(journey.Segments.Skip(number), s => Assert.Equal("todo", s.State));
    }

    [Theory]
    [InlineData(WorkStatus.Todo, null, "idle")]
    [InlineData(WorkStatus.InProgress, "unknown", "idle")]
    [InlineData(WorkStatus.Review, null, "idle")]
    [InlineData(WorkStatus.Done, "done", "done")]
    public void BoardOnlyCards_HaveNoRail(WorkStatus status, string? kind, string chip)
    {
        var journey = FleetCardJourney.Map(new(status, kind, Claimed: true, HasPr: true, Blocked: true));
        Assert.False(journey.Visible);
        Assert.Equal(chip, journey.Status);
    }

    [Theory]
    [InlineData("qa", "QA failed")]
    [InlineData("review", "changes requested")]
    [InlineData("building", "lease lost")]
    [InlineData("deploy", "blocked")]
    public void FailuresOverrideNormalOwner(string kind, string reason)
    {
        var journey = FleetCardJourney.Map(new(WorkStatus.InProgress, kind, Blocked: true,
            LeaseLost: kind == "building", QaPassed: kind == "qa" ? false : null,
            ReviewVerdict: kind == "review" ? "changes" : null));
        Assert.Equal("stuck", journey.Status);
        Assert.Equal($"Stuck: {reason}", journey.Text);
        Assert.Single(journey.Segments, s => s.State == "stuck");
        Assert.DoesNotContain(journey.Segments, s => s.State is "current" or "your-turn");
    }

    [Fact]
    public void MissingMilestones_AreNotInvented()
    {
        var journey = FleetCardJourney.Map(new(WorkStatus.Review, "deploy"));
        Assert.Equal("todo", journey.Segments[3].State);
        Assert.Equal("todo", journey.Segments[6].State);
        var done = FleetCardJourney.Map(new(WorkStatus.Done, "building", Blocked: true, LeaseLost: true));
        Assert.Equal("done", done.Status);
        Assert.All(done.Segments.Skip(3).Take(5), s => Assert.Equal("todo", s.State));
    }

    [Fact]
    public void ClaimAndBoardStatusRefineTheBuildStage()
    {
        var input = new FleetJourneyInput(WorkStatus.Todo, "queued", Claimed: true);
        Assert.Equal("Fleet claimed", FleetCardJourney.Map(input).Text);
        Assert.Equal("Fleet building", FleetCardJourney.Map(input with { Status = WorkStatus.InProgress }).Text);
        Assert.Equal("Your turn: review", FleetCardJourney.Map(input with { Status = WorkStatus.Review }).Text);
        Assert.Equal("Fleet queued", FleetCardJourney.Map(input with { Claimed = false, HasPr = true }).Text);
    }

    [Fact]
    public void ActiveReviewAndRecordedApprovalsDoNotAskAgain()
    {
        var input = new FleetJourneyInput(WorkStatus.Review, "review");
        Assert.Equal("fleet", FleetCardJourney.Map(input with { Reviewing = true }).Status);
        Assert.Equal("fleet", FleetCardJourney.Map(input with { ReviewVerdict = "approved" }).Status);
        Assert.Equal("Fleet deploying", FleetCardJourney.Map(input with { Kind = "deploy", DeployApproved = true }).Text);
        Assert.Equal("done", FleetCardJourney.Map(input with { Deployed = true }).Status);
    }
}
