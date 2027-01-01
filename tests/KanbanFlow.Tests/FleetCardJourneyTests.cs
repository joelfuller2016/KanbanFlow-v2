using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetCardJourneyTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task DoneCard_AfterQueueWindow_ShowsRailOnlyWithFleetHistory(bool pipeline, bool handoff)
    {
        using var factory = new SqliteTestFactory();
        await using var db = factory.CreateDbContext();
        var project = new Project { Name = "History" };
        var feature = new Feature { Name = "Cards", Project = project };
        var card = new TaskItem { Name = "Finished", Feature = feature, Status = WorkStatus.Done };
        db.Tasks.Add(card);
        await db.SaveChangesAsync();

        var completed = DateTime.UtcNow.AddDays(-2);
        if (pipeline || handoff)
            db.FleetWorkQueueItems.Add(new()
            {
                ProjectId = project.Id, TaskId = card.Id, QueuedBy = "owner", Position = 1,
                Status = FleetWorkQueueStatuses.Done, QueuedAt = completed, UpdatedAt = completed
            });
        if (pipeline)
            db.FleetCardPipelines.Add(new() { TaskId = card.Id, ProjectId = project.Id, Stage = "done" });
        if (handoff)
            db.FleetTaskHandoffs.Add(new()
            {
                TaskId = card.Id, AgentName = "builder", Summary = "Finished", CreatedAt = completed
            });
        await db.SaveChangesAsync();

        var clock = TimeProvider.System;
        var queue = new FleetWorkQueueStore(factory, clock, new(factory), new(factory, clock, new()), null!);
        var items = await queue.ListPipelineAsync(project.Id);
        Assert.Empty(items);
        var status = FleetCardStatusComposer.Map(card, items.SingleOrDefault(), null, null);
        Assert.Equal("done", status?.Kind);
        var snapshot = await FleetJourneyEvidence.ForProjectAsync(project, factory);
        var journey = FleetCardJourney.ForCard(card.Status, status, snapshot[card.Id], queued: false);
        Assert.Equal(pipeline || handoff, journey.Visible);
        Assert.Equal("Done", journey.Text);
    }

    [Fact]
    public async Task SameProject_OnlyReportsLeaseLossConfirmedByFreshRead()
    {
        using var factory = new SqliteTestFactory();
        await using var db = factory.CreateDbContext();
        var project = new Project { Name = "Renewals" };
        var card = new TaskItem { Name = "Build", Feature = new Feature { Name = "Cards", Project = project } };
        db.Tasks.Add(card);
        await db.SaveChangesAsync();
        var start = DateTime.UtcNow;
        var lease = new FleetTaskLease
        {
            TaskId = card.Id, LaneId = "dev", MachineId = "runner", ExpiresAt = start.AddSeconds(5)
        };
        db.FleetTaskLeases.Add(lease);
        await db.SaveChangesAsync();
        var first = await FleetJourneyEvidence.ForProjectAsync(project, factory, start);
        lease.ExpiresAt = start.AddSeconds(25);
        await db.SaveChangesAsync();

        Assert.False(first[card.Id].LeaseLost(start.AddSeconds(6)));
        var renewed = await FleetJourneyEvidence.ForProjectAsync(project, factory, start.AddSeconds(15));
        Assert.Equal(lease.ExpiresAt, renewed[card.Id].LeaseExpiry);
        Assert.False(renewed[card.Id].LeaseLost(start.AddSeconds(26)));
        var expired = await FleetJourneyEvidence.ForProjectAsync(project, factory, start.AddSeconds(30));
        Assert.True(expired[card.Id].LeaseLost(start.AddSeconds(30)));
        Assert.False(expired[card.Id].LeaseLost(start.AddSeconds(45)));
    }

    [Theory]
    [InlineData("queued", 0)]
    [InlineData("dispatched", 1)]
    [InlineData("building", 2)]
    public void FailedQa_RemainsVisibleDuringRework(string kind, int current)
    {
        var evidence = new FleetJourneyEvidence(null, false, false, true, null, DateTime.UtcNow, "build");
        var journey = FleetCardJourney.ForCard(WorkStatus.InProgress,
            new(1, kind, kind, 1, null, true), evidence, queued: kind == "queued");
        Assert.Equal("fleet", journey.Status);
        Assert.Equal("Fleet reworking: QA failed", journey.Text);
        Assert.Equal("current", journey.Segments[current].State);
        Assert.Equal("stuck", journey.Segments[5].State);
    }

    [Fact]
    public void ReviewQueue_WaitsForBotAndNeverRequestsOwnerReview()
    {
        var review = new FleetCardStatusView(1, "Review", "review", 1, null, true);
        var queued = FleetCardJourney.ForCard(WorkStatus.Review, review, null, queued: true);
        Assert.Equal("Waiting for reviewer bot", queued.Text);
        Assert.Equal("fleet", queued.Status);
        Assert.Equal("current", queued.Segments[4].State);
        Assert.Equal("Fleet review", FleetCardJourney.ForCard(WorkStatus.Review,
            review with { LaneId = "bot" }, null, queued: false).Text);
        Assert.Equal("fleet", FleetCardJourney.ForCard(WorkStatus.Review, review, null, queued: false).Status);
        var deploy = review with { Kind = "deploy" };
        Assert.Equal("fleet", FleetCardJourney.ForCard(WorkStatus.Review, deploy, null, queued: true).Status);
        var pending = new FleetJourneyEvidence("approved", true, false, true, null, DateTime.UtcNow, "deploy");
        Assert.Equal("you", FleetCardJourney.ForCard(WorkStatus.Review, deploy, pending, queued: true).Status);
    }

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
    [InlineData("review", 5, "Review", "Fleet review")]
    [InlineData("qa", 6, "QA", "Fleet QA")]
    [InlineData("qa", 7, "Merged", "Merged")]
    [InlineData("deploy", 8, "Deploy approval", "Your turn: deploy")]
    [InlineData("done", 9, "Done", "Done")]
    public void Journey_ReportsStageAndOwner(string kind, int number, string name, string text)
    {
        var journey = FleetCardJourney.Map(new(WorkStatus.Todo, kind, HasQueueHistory: true,
            HasPr: number >= 4, ReviewVerdict: number > 5 ? "approved" : null,
            QaPassed: number > 6 ? true : null, Merged: number >= 7, DeployApproved: number > 8,
            DeployApprovalPending: number == 8));
        var owner = number == 8;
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
        Assert.Equal("Fleet review", FleetCardJourney.Map(input with { Status = WorkStatus.Review }).Text);
        Assert.Equal("Fleet queued", FleetCardJourney.Map(input with { Claimed = false, HasPr = true }).Text);
    }

    [Fact]
    public void ActiveReviewAndRecordedApprovalsDoNotAskAgain()
    {
        var input = new FleetJourneyInput(WorkStatus.Review, "review");
        Assert.Equal("fleet", FleetCardJourney.Map(input).Status);
        Assert.Equal("fleet", FleetCardJourney.Map(input with { ReviewVerdict = "approved" }).Status);
        Assert.Equal("Fleet deploying", FleetCardJourney.Map(input with { Kind = "deploy", DeployApproved = true }).Text);
        Assert.Equal("done", FleetCardJourney.Map(input with { Deployed = true }).Status);
    }
}
