using System.Net.Http.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Workflows;
using KanbanFlow.Services;
using KanbanFlow.Services.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class NeedsYouTests : IDisposable
{
    private const string Pr = "https://github.com/example/repo/pull/12";
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly SqliteTestFactory factory = new();
    private readonly AppDbContext db;
    private readonly Feature feature = new() { Name = "Inbox", Project = new Project { Name = "Board" } };

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    public NeedsYouTests() => db = factory.CreateDbContext();

    public void Dispose()
    {
        db.Dispose();
        factory.Dispose();
    }

    private TaskItem Card(WorkStatus status = WorkStatus.Todo, int hours = 1, Feature? other = null)
    {
        var card = new TaskItem { Feature = other ?? feature, Name = "Work", Status = status, UpdatedAt = Now.AddHours(-hours) };
        db.Tasks.Add(card);
        db.SaveChanges();
        return card;
    }

    private async Task<NeedsYouInbox> Read(int? hours = null)
    {
        db.SaveChanges();
        var config = new ConfigurationManager();
        if (hours != null) config["NeedsYou:StaleHours"] = hours.ToString();
        return await new NeedsYouService(factory, new Clock(), config).GetAsync();
    }

    [Fact]
    public async Task MapSharesOnlyStuckCardsAcrossViewersUntilExpiry()
    {
        var clock = new Clock();
        var cache = new FleetStuckCache(clock);
        NeedsYouService Viewer() => new(factory, clock, new ConfigurationManager());
        var failed = Card();
        Card().WorkerBlocked = true;
        db.FleetTaskHandoffs.Add(new() { TaskId = failed.Id, AgentName = "worker", Summary = "CI", Outcome = "failed" });
        await db.SaveChangesAsync();

        var first = await cache.GetAsync(Viewer(), default);
        Assert.Equal(failed.Id, Assert.Single(first).Key);
        failed.Status = WorkStatus.Done;
        await db.SaveChangesAsync();
        clock.Current = clock.Current.AddSeconds(4);
        Assert.Same(first, await cache.GetAsync(Viewer(), default));
        clock.Current = clock.Current.AddSeconds(1);
        Assert.Empty(await cache.GetAsync(Viewer(), default));
    }

    [Fact]
    public async Task CombinesProjectsWithOneRowPerCardAndOldestFirstWithinPriority()
    {
        var stale = Card(WorkStatus.InProgress, 24);
        var blocked = Card(hours: 72);
        blocked.WorkerBlocked = true;
        var review = Card(WorkStatus.Review, 5, new Feature { Name = "UI", Project = new Project { Name = "Other" } });
        review.Attachments.Add(new TaskAttachment { SourceUrl = Pr });
        var deploy = Card(WorkStatus.Review);
        deploy.Attachments.Add(new TaskAttachment { SourceUrl = "https://github.com/org/repo/pull/738" });
        db.FleetCardPipelines.Add(new() { TaskId = deploy.Id, ProjectId = feature.ProjectId, Stage = "deploy", UpdatedAt = Now.AddHours(-7) });
        var qa = Card(WorkStatus.Review);
        qa.Attachments.Add(new TaskAttachment { SourceUrl = Pr });
        db.FleetCardPipelines.Add(new() { TaskId = qa.Id, ProjectId = feature.ProjectId, QaPassed = false, UpdatedAt = Now.AddHours(-2) });
        var checks = Card();
        db.FleetTaskHandoffs.Add(new() { TaskId = checks.Id, AgentName = "worker", Summary = "CI", Outcome = "failed", CreatedAt = Now.AddHours(-3) });

        var inbox = await Read();
        Assert.Equal([checks.Id, qa.Id, deploy.Id, review.Id, blocked.Id, stale.Id], inbox.Items.Select(i => i.TaskId));
        Assert.Equal(["stuck", "stuck", "deploy", "review", "blocked", "stale"], inbox.Items.Select(i => i.ReasonKind));
        Assert.Equal(2, inbox.CountsByKind["stuck"]);
        Assert.Equal(4, inbox.OwnerCount);
        Assert.Equal("Other", inbox.Items[3].ProjectName);
        Assert.Equal(Pr, inbox.Items[3].ActionUrl);
        Assert.Equal(Now.AddHours(-2), inbox.Items[1].Since);
        Assert.Equal(DateTimeKind.Utc, inbox.Items[1].Since.Kind);
        Assert.Same(inbox, inbox.ForProject(null));
        var other = inbox.ForProject(review.Feature.ProjectId);
        Assert.Equal([review.Id], other.Items.Select(i => i.TaskId));
        Assert.Equal(1, other.CountsByKind["review"]);
        Assert.Equal(0, other.CountsByKind["stuck"]);
        Assert.Equal(1, other.OwnerCount);
        Assert.Equal(["Board", "Other"], inbox.ProjectsInUrgencyOrder().Select(p => p.ProjectName));
    }

    [Fact]
    public async Task DeployApprovalLeavesFormalReviewPending()
    {
        var card = Card(WorkStatus.Review);
        card.Attachments.Add(new() { SourceUrl = Pr });
        var pipeline = new FleetCardPipeline { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = "deploy",
            ReviewRecorded = true, ReviewVerdict = FleetReviewVerdicts.Automated };
        db.FleetCardPipelines.Add(pipeline);
        var deploy = Assert.Single((await Read()).Items);
        Assert.Equal("deploy", deploy.ReasonKind);
        Assert.Contains("Formal review", deploy.Reason);
        Assert.Equal("approve", (await FleetDecision.ReadAsync(db, null, default))[card.Id].Primary);

        pipeline.DeployApproved = true;
        var reminder = Assert.Single((await Read()).Items);
        Assert.True(reminder.IsPullReview);
        Assert.Equal(Pr, reminder.ActionUrl);
        pipeline.ReviewVerdict = FleetReviewVerdicts.Approved;
        Assert.Empty((await Read()).Items);
    }

    [Fact]
    public async Task ReviewNeedsValidPrAndHumanApprovalClearsIt()
    {
        Card(WorkStatus.Review);
        Card(WorkStatus.Review).Attachments.Add(new TaskAttachment { SourceUrl = "javascript:bad/pull/1" });
        var card = Card(WorkStatus.Review);
        db.FleetTaskHandoffs.Add(new() { TaskId = card.Id, AgentName = "agent", Summary = "PR", PrUrl = Pr });
        var pipeline = new FleetCardPipeline { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = "review", ReviewRecorded = true, ReviewVerdict = "approved", Reviewer = "codex" };
        db.FleetCardPipelines.Add(pipeline);
        Assert.Equal(Pr, Assert.Single((await Read()).Items).ActionUrl);
        pipeline.Reviewer = "Joel";
        Assert.Empty((await Read()).Items);
        pipeline.Stage = "deploy";
        pipeline.DeployApproved = true;
        Assert.Empty((await Read()).Items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HumanApprovalDoesNotFollowAReplacementPull(bool newPacket)
    {
        var card = Card(WorkStatus.Review);
        db.FleetTaskHandoffs.Add(new() { TaskId = card.Id, AgentName = "agent", Summary = "PR",
            PrUrl = Pr, CreatedAt = Now.AddHours(-2) });
        var pipeline = new FleetCardPipeline { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = "review",
            ReviewRecorded = true, ReviewVerdict = "approved", Reviewer = "Joel", UpdatedAt = Now.AddHours(-1) };
        db.FleetCardPipelines.Add(pipeline);
        card.Attachments.Add(new() { SourceUrl = Pr + "/files", CreatedAt = Now.AddMinutes(-30) });
        Assert.Empty((await Read()).Items);

        const string newer = "https://github.com/example/repo/pull/13";
        if (newPacket)
        {
            db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = FleetCardEventKinds.Review,
                Actor = "Joel", Message = "Approved", CreatedAt = pipeline.UpdatedAt });
            var packet = new FleetTaskHandoff { TaskId = card.Id, AgentName = "agent", Summary = "New",
                Packet = true, PrUrl = newer, CreatedAt = Now };
            db.FleetTaskHandoffs.Add(packet);
            db.SaveChanges();
            pipeline.LastHandoffId = packet.Id;
            pipeline.UpdatedAt = Now;
        }
        else
            card.Attachments.Add(new() { ExternalAttachmentId = "13", SourceUrl = newer, CreatedAt = Now });
        var item = Assert.Single((await Read()).Items);
        Assert.Equal("review", item.ReasonKind);
        Assert.Equal(newer, item.ActionUrl);
    }

    [Fact]
    public async Task HandoffFailureNamesSourceUntilSuccessfulDeployment()
    {
        var card = Card(WorkStatus.Review);
        db.FleetTaskHandoffs.Add(new() { TaskId = card.Id, AgentName = "worker", Summary = "CI",
            Stage = "build", Outcome = "failed", CreatedAt = Now.AddHours(-2) });
        var item = Assert.Single((await Read()).Items);
        Assert.Contains("handoff", item.Reason);
        Assert.Contains("build", item.Reason);
        Assert.Contains("failed", item.Reason);
        Assert.Equal($"/project/{feature.ProjectId}?task={card.Id}#handoff-{db.FleetTaskHandoffs.Single().Id}", item.ActionUrl);
        db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = FleetCardEventKinds.Deployed,
            Message = "Deployed", Actor = "worker", CreatedAt = Now });
        Assert.Empty((await Read()).Items);
    }

    [Theory]
    [InlineData(null, "state not synced yet")]
    [InlineData("pr-opened", "open")]
    [InlineData("merged", "merged")]
    [InlineData("pr-closed", "closed")]
    [InlineData("status", "open")]
    public async Task HandoffPullUsesOnlyMatchingObservationsOnBoardAndSearch(string? kind, string expected)
    {
        var card = Card(WorkStatus.Review);
        db.FleetCardPipelines.Add(new() { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = "deploy" });
        db.FleetTaskHandoffs.Add(new() { TaskId = card.Id, Packet = true, PrUrl = Pr, Summary = "Ready", AgentName = "worker" });
        if (kind != null)
        {
            db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = "pr-closed", Actor = "github-sync",
                Detail = Pr, Message = "Closed", CreatedAt = Now.AddMinutes(-2) });
            db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = kind, Actor = "github-sync",
                Detail = Pr, Message = "PR #12 reopened.", CreatedAt = Now.AddMinutes(-1) });
        }
        db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = "merged", Actor = "github-sync",
            Detail = "https://github.com/example/other/pull/12", Message = "Merged", CreatedAt = Now });
        await db.SaveChangesAsync();
        var decision = (await FleetDecision.ReadAsync(db, null, default))[card.Id];
        Assert.Equal($"PR #12 · {expected}", decision.PrLabel);
        var match = Assert.Single(await CardSearch.FindAsync(db, $"#{card.Id}", null, default));
        Assert.Equal(expected == "closed" ? "Deploy · PR #12 was closed without merging" : "Deploy", match.Column);
        var work = new FleetStageState(decision.Stage, "queued", null, null, null) { Decision = decision };
        Assert.StartsWith(match.Column, work.ChipText(FleetCardJourney.Map(new(card.Status, "deploy"))));
        Assert.Equal(WorkStatus.Review, card.Status);
    }

    [Fact]
    public async Task CachedClosureBlocksDeployWithoutAnotherFetch()
    {
        var card = Card(WorkStatus.Review);
        var url = "https://github.com/example/repo/pull/13";
        card.Attachments.Add(new TaskAttachment { SourceUrl = url });
        db.FleetCardPipelines.Add(new() { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = "deploy" });
        db.SaveChanges();
        var client = new FakeGitHub();
        using var logs = LoggerFactory.Create(_ => { });
        var clock = new Clock();
        var cache = new GitHubReadCache(client, new FleetWorkerOptions(), clock,
            logs.CreateLogger<GitHubReadCache>(), GitHubRepoAllowlist.AllowAll);
        await cache.GetPullAsync("example", "repo", 13, default);
        clock.Current = clock.Current.AddHours(1);
        Assert.False(cache.TryGetFreshPull("example", "repo", 13, out _));
        var before = client.Calls;
        var inbox = await new NeedsYouService(factory, new Clock(), new ConfigurationManager(), cache).GetAsync();
        var item = Assert.Single(inbox.Items);
        Assert.Equal("stuck", item.ReasonKind);
        Assert.Contains("PR #13 was closed without merging", item.Reason);
        Assert.Equal(before, client.Calls);
    }

    [Theory]
    [InlineData("checks", "PR #12")]
    [InlineData("expired", "lease expired")]
    [InlineData("error", "with an error")]
    [InlineData("handoff", "handoff #")]
    public async Task WaitingForQaDoesNotHideIndependentFailure(string failure, string expected)
    {
        var card = Card();
        db.FleetCardPipelines.Add(new() { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = "qa",
            ReviewRecorded = true, ReviewVerdict = FleetReviewVerdicts.Approved, GitHubPrUrl = Pr });
        if (failure == "expired")
            db.FleetTaskLeases.Add(new() { TaskId = card.Id, MachineId = "pc", LaneId = "lane", ExpiresAt = Now.AddMinutes(-1) });
        if (failure == "error")
            db.FleetTaskLeaseHistories.Add(new() { TaskId = card.Id, MachineId = "pc", LaneId = "lane", EndReason = "error", EndedAt = Now });
        if (failure == "handoff")
            db.FleetTaskHandoffs.Add(new() { TaskId = card.Id, AgentName = "worker", Summary = "CI", Outcome = "failed" });
        await db.SaveChangesAsync();
        using var logs = LoggerFactory.Create(_ => { });
        var cache = new GitHubReadCache(new FakeGitHub(), new FleetWorkerOptions(), new Clock(),
            logs.CreateLogger<GitHubReadCache>(), GitHubRepoAllowlist.AllowAll);
        if (failure == "checks") await cache.GetPullAsync("example", "repo", 12, default);
        var service = new NeedsYouService(factory, new Clock(), new ConfigurationManager(), cache);
        var item = Assert.Single((await service.GetAsync()).Items);
        Assert.Equal("stuck", item.ReasonKind);
        Assert.Contains(expected, item.Reason);
    }

    [Theory]
    [InlineData(null, FleetCardEventKinds.Qa)]
    [InlineData(FleetCardEventKinds.Status, "owner-retry")]
    [InlineData(FleetCardEventKinds.Qa, "owner-reassign")]
    [InlineData(FleetCardEventKinds.Status, "owner-stop")]
    public async Task HumanQaSurvivesRequeueReopenAndProgressUntilResultOrOwnerAction(string? request, string reset)
    {
        const string stage = "build";
        var card = Card();
        db.FleetCardPipelines.Add(new() { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = stage,
            GitHubPrUrl = Pr, GitHubPrState = "open", QaPassed = false,
            QaFindings = request == null ? "A human must QA this card." : "QA failed.", UpdatedAt = Now });
        if (request != null)
            db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = request, Actor = "worker",
                Message = "Worker gave up.", CreatedAt = Now });
        db.FleetWorkQueueItems.Add(new() { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = stage,
            Status = "queued", QueuedBy = "owner", Position = 1 });
        Assert.Contains("human must QA", Assert.Single((await Read()).Items).Reason);

        foreach (var (actor, message) in new[] { (FleetPullLink.SyncActor, "PR #12 reopened."), ("replacement", "Reworking the failing test.") })
        {
            db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = FleetCardEventKinds.Status, Actor = actor,
                Message = message, Detail = Pr, CreatedAt = Now.AddMinutes(1) });
            var item = Assert.Single((await Read()).Items);
            var decision = (await FleetDecision.ReadAsync(db, null, default))[card.Id];
            Assert.Equal(FleetActor.Owner, decision.Actor);
            Assert.Contains("A human must QA this card.", decision.Next);
            Assert.Equal(decision.Next, item.Reason);
        }
        db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = reset, Actor = "owner",
            Message = reset == FleetCardEventKinds.Qa ? "QA failed on TEST." : "Requeued", CreatedAt = Now.AddMinutes(2) });
        Assert.Empty((await Read()).Items);
        Assert.Equal(FleetActor.Bot, (await FleetDecision.ReadAsync(db, null, default))[card.Id].Actor);

        card.WorkerBlocked = true;
        await db.SaveChangesAsync();
        Assert.Equal(FleetActor.Owner, (await FleetDecision.ReadAsync(db, null, default))[card.Id].Actor);
    }

    [Fact]
    public async Task OnlyLiveLanesOnTheTargetMachineResolvePinsAndDeployNeedsALiveRole()
    {
        var clock = new Clock();
        await new FleetAssignmentStore(factory).EnsureReadyAsync();
        var beats = new FleetHeartbeatStore(factory, clock, new FleetWorkerOptions())
        {
            ReadInventory = _ => Task.FromResult(new FleetInventory(Now, true, []))
        };
        var inbox = new NeedsYouService(factory, clock, new ConfigurationManager(), heartbeats: beats);
        var build = Card();
        var deploy = Card();
        var vm = Card();
        db.FleetWorkQueueItems.AddRange(
            new FleetWorkQueueItem { TaskId = vm.Id, ProjectId = feature.ProjectId, Status = "queued",
                QueuedBy = "owner", TargetMachineId = "vm:Runner", TargetLaneId = "VmLane", Position = 3 },
            new FleetWorkQueueItem { TaskId = build.Id, ProjectId = feature.ProjectId, Status = "queued",
                QueuedBy = "owner", TargetMachineId = "pc:Desk", TargetLaneId = "Old", Position = 1 },
            new FleetWorkQueueItem { TaskId = deploy.Id, ProjectId = feature.ProjectId, Status = "queued",
                QueuedBy = "owner", Stage = "deploy", Role = "deployer", Position = 2 });
        db.FleetCardPipelines.Add(new() { TaskId = deploy.Id, ProjectId = feature.ProjectId, Stage = "deploy",
            GitHubPrUrl = Pr, GitHubPrState = "closed" });
        await db.SaveChangesAsync();
        async Task Report(string name, string role) => await beats.RecordAsync(new(name, null, null, null, null, null,
            null, null, null, null, null, null, Lanes: System.Text.Json.JsonSerializer.SerializeToElement(
                new[] { new { laneId = "old", state = "working", role } })), default);
        await Report("Other", "dev");
        var items = (await inbox.GetAsync()).Items.ToDictionary(i => i.TaskId);
        Assert.DoesNotContain(vm.Id, items.Keys);
        Assert.Equal("Pinned to lane Old, which no longer exists. Unpin or reassign.", items[build.Id].Reason);
        Assert.EndsWith("#worker-bar", items[build.Id].ActionUrl);
        Assert.Contains("No lane configured has the deployer role", items[deploy.Id].Reason);
        Assert.Contains("PR #12 was closed", items[deploy.Id].Reason);
        Assert.Equal("Old", (await db.FleetWorkQueueItems.AsNoTracking().SingleAsync(q => q.TaskId == build.Id)).TargetLaneId);
        var snapshot = new PcSnapshot(Now, null, 1, 2, [], [new("old", 0)]);
        await beats.RecordAsync(new("Desk", null, null, null, null, null, null, null, null, null, null, null,
            Snapshot: System.Text.Json.JsonSerializer.SerializeToElement(snapshot)), default);
        Assert.Equal(deploy.Id, Assert.Single((await inbox.GetAsync()).Items).TaskId);
        await Report("DESK", "deployer");
        var closed = Assert.Single((await inbox.GetAsync()).Items);
        Assert.Equal(deploy.Id, closed.TaskId);
        Assert.DoesNotContain("deployer", closed.Reason);
        clock.Current = Now.AddMinutes(4);
        items = (await inbox.GetAsync()).Items.ToDictionary(i => i.TaskId);
        Assert.Equal(2, items.Count);
        Assert.Contains("No online lane has the deployer role", items[deploy.Id].Reason);
    }

    [Theory]
    [InlineData("machine", "running", null)]
    [InlineData("machine", "stopped", "No online lane has the deployer role")]
    [InlineData("assignment", "running", null)]
    [InlineData("assignment", "deallocated", "No online lane has the deployer role")]
    [InlineData("slot", "running", null)]
    [InlineData("slot", "stopped", "No online lane has the deployer role")]
    [InlineData("azure", null, "No online lane has the deployer role")]
    [InlineData("machine", null, null)]
    [InlineData("unavailable", null, null)]
    [InlineData("none", "running", "No lane configured has the deployer role")]
    public async Task DeployWarningUsesVmInventoryAndRegistry(string source, string? power, string? expected)
    {
        var card = Card();
        var registry = new FleetAssignmentStore(factory);
        await registry.HeartbeatAsync(new("vm:Runner", Roles: source is "machine" or "azure" ? ["deployer"] : ["qa"]));
        if (source == "assignment")
            await registry.UpsertAsync(new("vm:Runner", feature.ProjectId, Roles: ["deployer"]));
        var json = System.Text.Json.JsonSerializer.Serialize(new { generated = Now, pcs = Array.Empty<object>(),
            vms = new[] { new { name = "Runner", power, slots = new[] { new { slot = 1, role = source == "slot" ? "deployer" : "qa" } } } } });
        var azure = new AzureVmDiscovery(new FleetWorkerOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AzureVmDiscovery>.Instance);
        if (source == "azure")
            azure.ReplaceSnapshot(new(Now, [new TeamMachine("Runner", false) { IsVm = true, Power = "stopped" }], null));
        var beats = new FleetHeartbeatStore(factory, new Clock(), new FleetWorkerOptions(), azure)
        {
            ReadInventory = _ => Task.FromResult(TeamMapFeed.ParseInventory(source == "unavailable" ? null : json, Now))
        };
        db.FleetWorkQueueItems.Add(new() { TaskId = card.Id, ProjectId = feature.ProjectId, Status = "queued",
            QueuedBy = "owner", Stage = "deploy", Role = "deployer", Position = 1 });
        await db.SaveChangesAsync();
        var decisions = await FleetDecision.ReadAsync(db, null, default, utcNow: Now, heartbeats: beats);
        Assert.Equal(expected, decisions.GetValueOrDefault(card.Id)?.QueueWarning);
        var inbox = await new NeedsYouService(factory, new Clock(), new ConfigurationManager(), heartbeats: beats).GetAsync();
        Assert.Equal(expected, inbox.Items.SingleOrDefault()?.Reason);
    }

    [Fact]
    public async Task FreshCachedChecksOverrideReviewWithoutFetching()
    {
        Card(WorkStatus.Review).Attachments.Add(new TaskAttachment { SourceUrl = Pr });
        db.SaveChanges();
        var client = new FakeGitHub();
        using var logs = LoggerFactory.Create(_ => { });
        var cache = new GitHubReadCache(client, new FleetWorkerOptions(), new Clock(),
            logs.CreateLogger<GitHubReadCache>(), GitHubRepoAllowlist.AllowAll);
        var service = new NeedsYouService(factory, new Clock(), new ConfigurationManager(), cache);
        Assert.Equal("review", Assert.Single((await service.GetAsync()).Items).ReasonKind);
        Assert.Equal(0, client.Calls);
        await cache.GetPullAsync("example", "repo", 12, default);
        var item = Assert.Single((await service.GetAsync()).Items);
        Assert.Equal("stuck", item.ReasonKind);
        Assert.Equal(Pr + "/checks", item.ActionUrl);
        Assert.Contains("build", item.Reason);
        Assert.Equal(2, client.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewerAttachmentOrActiveLinkSupersedesHandoff(bool external)
    {
        var card = Card(WorkStatus.Review);
        const string newer = "https://github.com/example/repo/pull/13";
        db.FleetTaskHandoffs.Add(new() { TaskId = card.Id, AgentName = "agent", Summary = "PR",
            PrUrl = Pr, CreatedAt = Now.AddHours(-1) });
        if (external)
            card.ExternalLinks.Add(new() { RepositoryExternalId = "1", RepositoryOwner = "example",
                RepositoryName = "repo", ExternalNumber = 13, Url = newer, UpdatedAt = Now });
        else
            card.Attachments.Add(new() { SourceUrl = newer, CreatedAt = Now });
        Assert.Equal(newer, Assert.Single((await Read()).Items).ActionUrl);

        using var logs = LoggerFactory.Create(_ => { });
        var cache = new GitHubReadCache(new FakeGitHub(), new FleetWorkerOptions(), new Clock(),
            logs.CreateLogger<GitHubReadCache>(), GitHubRepoAllowlist.AllowAll);
        await cache.GetPullAsync("example", "repo", 12, default);
        var service = new NeedsYouService(factory, new Clock(), new ConfigurationManager(), cache);
        var item = Assert.Single((await service.GetAsync()).Items);
        Assert.Equal("review", item.ReasonKind);
        Assert.Equal(newer, item.ActionUrl);

        await cache.GetPullAsync("example", "repo", 13, default);
        item = Assert.Single((await service.GetAsync()).Items);
        Assert.Equal(Pr + "/checks", item.ActionUrl);
        Assert.Equal("stuck", item.ReasonKind);
    }

    private async Task<PlannedTask> ReportAsync(TaskItem card, string checks)
    {
        var request = new WorkRequest { Title = "Work", Idea = new Idea { Title = "Work" } };
        var brief = new BriefRevision { Request = request, Outcome = "OK", Acceptance = "OK", Author = "User" };
        var work = new PlannedTask { Request = request, Task = card, SpecificationHash = "hash", SpecificationJson = "{}",
            Plan = new PlanVersion { Request = request, Brief = brief, DraftJson = "{}" } };
        db.TaskEvidence.Add(new() { WorkItem = work, SpecificationVersion = work.SpecificationVersion,
            SpecificationHash = work.SpecificationHash, TaskStateHash = await WorkspaceService.TaskStateHashAsync(db, card.Id),
            Summary = "CI", Checks = checks, CodeReference = "abc", Author = "agent", CreatedAt = Now });
        return work;
    }

    [Theory]
    [InlineData("3,270 passed, no skipped or failed tests, zero build warnings. Production deployment 148 succeeded.", false)]
    [InlineData("no failed tests; build failed", true)]
    [InlineData("no tests failed", false)]
    [InlineData("0 tests failed", false)]
    [InlineData("no tests failed; build failed", true)]
    [InlineData("tests passed but lint failed", true)]
    [InlineData("tests passed but lint failed; lint passed", false)]
    [InlineData("lint failed; tests passed and lint passed", false)]
    [InlineData("tests passed then unit tests failed; unit tests passed", false)]
    [InlineData("build failed then passed", false)]
    [InlineData("build failed but lint passed", true)]
    [InlineData("0 failed, build failed", true)]
    [InlineData("build failed; build passed", false)]
    [InlineData("build failed; tests passed", true)]
    [InlineData("1 failed, 1 passed", true)]
    [InlineData("1,234 failed, 1,234 passed", true)]
    [InlineData("Failed: 1, Passed: 12", true)]
    [InlineData("failed", true)]
    [InlineData("dotnet test: 1 failed, 3566 passed", true)]
    [InlineData("build FAILED", true)]
    [InlineData("Failed! - Failed: 1, Passed: 12", true)]
    [InlineData("dotnet test: 0 failed, 3566 passed", false)]
    [InlineData("Passed! - Failed: 0, Passed: 12", false)]
    public async Task FailedEvidenceMustMatchCurrentSpecificationAndBoardState(string checks, bool failed)
    {
        var card = Card(WorkStatus.Review);
        var work = await ReportAsync(card, checks);
        if (!failed)
        {
            Assert.Equal("review", Assert.Single((await Read()).Items).ReasonKind);
            return;
        }
        var item = Assert.Single((await Read()).Items);
        Assert.Equal("stuck", item.ReasonKind);
        Assert.Contains("evidence", item.Reason);
        Assert.Equal(Now, item.Since);
        Assert.Equal($"/project/{feature.ProjectId}?task={card.Id}#evidence-{work.Evidence.Single().Id}", item.ActionUrl);
        if (checks == "build FAILED") Assert.Contains("build", item.Reason);
        work.SpecificationVersion++;
        var revised = await Read();
        Assert.Empty(revised.Items);
        Assert.Equal(0, revised.CountsByKind["stuck"]);
        work.SpecificationVersion--;
        work.SpecificationHash = "changed";
        Assert.Empty((await Read()).Items);
        work.SpecificationHash = "hash";
        card.Name = "Changed scope";
        Assert.Empty((await Read()).Items);
    }

    [Theory]
    [InlineData("handoff")]
    [InlineData("qa")]
    public async Task OnlyLaterSuccessResolvesCurrentEvidence(string source)
    {
        var card = Card(WorkStatus.Review);
        await ReportAsync(card, "build failed");
        void Success(DateTime at)
        {
            if (source == "handoff")
                db.FleetTaskHandoffs.Add(new() { TaskId = card.Id, AgentName = "worker", Summary = "CI", Outcome = "passed", CreatedAt = at });
            else
                db.FleetCardEvents.Add(new() { TaskId = card.Id, Kind = FleetCardEventKinds.Qa, Detail = "pass",
                    Actor = "worker", Message = "Passed", CreatedAt = at });
        }
        if (source == "qa")
            db.FleetCardPipelines.Add(new() { TaskId = card.Id, ProjectId = feature.ProjectId, QaPassed = true });
        Success(Now.AddMinutes(-1));
        Assert.Single((await Read()).Items);
        Success(Now.AddMinutes(1));
        Assert.Empty((await Read()).Items);
    }

    [Fact]
    public async Task StaleCardResurfacesWhenConfiguredClaimTtlExpires()
    {
        var card = Card(WorkStatus.InProgress, 48);
        card.ClaimedBy = "Joel";
        card.ClaimedAt = Now.AddHours(-2);
        db.SaveChanges();
        var service = new NeedsYouService(factory, new Clock(), new ConfigurationManager(),
            claimTtl: new ClaimTtlSetting(TimeSpan.FromHours(2)));
        Assert.Empty((await service.GetAsync()).Items);
        card.ClaimedAt = Now.AddHours(-3);
        Assert.Empty((await Read()).Items);
        Assert.Equal("stale", Assert.Single((await service.GetAsync()).Items).ReasonKind);
        card.ClaimedAt = null;
        Assert.Equal("stale", Assert.Single((await Read()).Items).ReasonKind);
    }

    [Fact]
    public async Task TimedWorkerLeaseTakesPrecedenceOverClaimTtl()
    {
        var card = Card(WorkStatus.InProgress, 48);
        card.ClaimedBy = "worker";
        card.ClaimedAt = Now.AddDays(-7);
        card.LeaseExpiresAt = Now.AddMinutes(5);
        Assert.Empty((await Read()).Items);
        card.ClaimedAt = Now;
        card.LeaseExpiresAt = Now;
        Assert.Equal("stuck", Assert.Single((await Read()).Items).ReasonKind);
    }

    private sealed class FakeGitHub : IGitHubReadClient
    {
        public int Calls { get; private set; }
        public Task<string?> ResolveCredentialAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string> GetAsync(string url, string? credential, CancellationToken ct)
        {
            Calls++;
            if (url.EndsWith("/pulls/13", StringComparison.Ordinal))
                return Task.FromResult("""{"number":13,"title":"New","html_url":"https://github.com/example/repo/pull/13","state":"closed"}""");
            return Task.FromResult(url.Contains("check-runs", StringComparison.Ordinal)
                ? """{"check_runs":[{"name":"build","status":"completed","conclusion":"failure"}]}"""
                : """{"number":12,"title":"PR","html_url":"https://github.com/example/repo/pull/12","draft":false,"head":{"ref":"work","sha":"abc123"}}""");
        }
    }

    [Fact]
    public async Task DependencyClearsWhenDoneAndStalenessHonorsThresholdAndClaim()
    {
        var prerequisite = Card();
        var card = Card(WorkStatus.InProgress, 8);
        card.Dependencies.Add(new() { Project = feature.Project, DependsOnTaskItem = prerequisite });
        Assert.Equal("blocked", Assert.Single((await Read()).Items).ReasonKind);
        prerequisite.Status = WorkStatus.Done;
        Assert.Empty((await Read()).Items);
        Assert.Equal("stale", Assert.Single((await Read(8)).Items).ReasonKind);
        card.ClaimedBy = "Joel";
        card.ClaimedAt = Now;
        Assert.Empty((await Read(8)).Items);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("error")]
    [InlineData("failed")]
    public async Task LatestLeaseFailureClearsOnReclaimOrNormalRelease(string reason)
    {
        var card = Card();
        var history = new FleetTaskLeaseHistory { TaskId = card.Id, MachineId = "pc", LaneId = "lane", EndReason = reason,
            EndedAt = Now.AddHours(-1), ExpiresAt = Now.AddHours(-2) };
        db.FleetTaskLeaseHistories.Add(history);
        Assert.Equal("stuck", Assert.Single((await Read()).Items).ReasonKind);
        var lease = new FleetTaskLease { TaskId = card.Id, MachineId = "pc", LaneId = "lane", ExpiresAt = Now.AddMinutes(5) };
        db.FleetTaskLeases.Add(lease);
        Assert.Empty((await Read()).Items);
        lease.ExpiresAt = Now.AddMinutes(-1);
        Assert.Equal(lease.ExpiresAt, Assert.Single((await Read()).Items).Since);
        db.FleetTaskLeases.Remove(lease);
        db.FleetTaskLeaseHistories.Add(new() { TaskId = card.Id, MachineId = "pc", LaneId = "lane", EndReason = "released", EndedAt = Now });
        Assert.Empty((await Read()).Items);
    }

    [Fact]
    public async Task MapUsesLatestLaneHistoryEvenWhenOlderCardRemainsStuck()
    {
        var first = Card();
        var second = Card();
        db.FleetTaskLeaseHistories.AddRange(
            new FleetTaskLeaseHistory { TaskId = first.Id, MachineId = "pc:Desk", LaneId = "CX", EndReason = "expired", EndedAt = Now },
            new FleetTaskLeaseHistory { TaskId = second.Id, MachineId = "pc:desk", LaneId = "cx", EndReason = "released", EndedAt = Now });
        Assert.Equal(first.Id, Assert.Single((await Read()).Items).TaskId);
        var phases = new FleetPhaseEventStore(factory, new Clock());
        var last = Assert.Single(await phases.LastTasksAsync(default));
        Assert.Equal(second.Id, last.Value);
        Assert.Equal(("PC:DESK", "CX"), last.Key);
    }

    [Fact]
    public async Task ExcludesCompletedAndArchivedWork()
    {
        Card(WorkStatus.Done).WorkerBlocked = true;
        var archived = Card();
        archived.WorkerBlocked = true;
        var request = new WorkRequest { Title = "Old", Idea = new Idea { Title = "Old" }, Archived = true };
        var brief = new BriefRevision { Request = request, Outcome = "OK", Acceptance = "OK", Author = "User" };
        db.PlannedTasks.Add(new() { Request = request, Task = archived, SpecificationHash = "hash", SpecificationJson = "{}",
            Plan = new PlanVersion { Request = request, Brief = brief, DraftJson = "{}" } });
        Assert.Empty((await Read()).Items);
    }

    [Fact]
    public async Task EndpointReturnsCountsAndDeepLink()
    {
        var card = Card();
        card.WorkerBlocked = true;
        db.SaveChanges();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        builder.Services.AddSingleton<TimeProvider>(new Clock());
        builder.Services.AddScoped<NeedsYouService>();
        await using var app = builder.Build();
        app.MapNeedsYou();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var inbox = await client.GetFromJsonAsync<NeedsYouInbox>("/api/needs-you");
        Assert.NotNull(inbox);
        Assert.Equal(1, inbox.CountsByKind["blocked"]);
        Assert.Equal(0, inbox.CountsByKind["review"]);
        Assert.Equal($"/project/{feature.ProjectId}?task={card.Id}", Assert.Single(inbox.Items).ActionUrl);
    }

    private sealed class InboxNavigation : NavigationManager
    {
        public InboxNavigation(string path) => Initialize("http://localhost/", "http://localhost" + path);
    }

    [Theory]
    [InlineData("/needs-you", false)]
    [InlineData("/needs-you?kind=stuck", true)]
    public async Task PageFiltersStuckAndCollapsesOnlyStaleWork(string path, bool filtered)
    {
        Card(WorkStatus.InProgress, 48);
        Card().WorkerBlocked = true;
        Card().LeaseExpiresAt = Now.AddMinutes(-5);
        db.SaveChanges();
        var doc = await RenderAsync(path);
        Assert.Single(doc.QuerySelectorAll("article.stuck"));
        Assert.Equal(!filtered, doc.QuerySelector("article.blocked") != null);
        Assert.Equal(!filtered, doc.QuerySelector("details:not([open]) article.stale") != null);
        Assert.Equal("page", doc.QuerySelector("[data-testid=needs-you-project-all]")!.GetAttribute("aria-current"));
        Assert.Contains("All projects", doc.QuerySelector("[data-testid=needs-you-project-all]")!.TextContent);
    }

    [Fact]
    public async Task PageDefaultsToAllProjectsAndFiltersOneProjectFromTheQuery()
    {
        var boardStuck = Card();
        boardStuck.LeaseExpiresAt = Now.AddMinutes(-5);
        var other = new Feature { Name = "UI", Project = new Project { Name = "Other" } };
        var otherBlocked = Card(hours: 4, other: other);
        otherBlocked.WorkerBlocked = true;
        var otherReview = Card(WorkStatus.Review, 2, other);
        otherReview.Comments.Add(new() { Type = CommentType.Verification, Text = "Human acceptance is pending.", CreatedAt = Now.AddHours(-2) });
        db.SaveChanges();

        var all = await RenderAsync("/needs-you");
        Assert.Equal(3, all.QuerySelectorAll("article").Length);
        Assert.Contains("Board", all.Body!.TextContent);
        Assert.Contains("Other", all.Body.TextContent);
        Assert.Equal(["stuck", "review", "blocked"], all.QuerySelectorAll("section > h2").Select(s => s.Id));
        Assert.Contains("Sorted by urgency", all.Body.TextContent);
        Assert.Equal($"/needs-you?project={other.ProjectId}",
            all.QuerySelector($"[data-testid=needs-you-project-{other.ProjectId}]")!.GetAttribute("href"));

        var filtered = await RenderAsync($"/needs-you?project={other.ProjectId}");
        Assert.Equal(2, filtered.QuerySelectorAll("article").Length);
        Assert.All(filtered.QuerySelectorAll("article .meta span"), chip => Assert.Equal("Other", chip.TextContent));
        Assert.Null(filtered.QuerySelector("article.stuck"));
        Assert.Equal(["review", "blocked"], filtered.QuerySelectorAll("section > h2").Select(s => s.Id));
        Assert.Contains("· 1", filtered.QuerySelector("h1")!.TextContent);
        Assert.Equal("page", filtered.QuerySelector($"[data-testid=needs-you-project-{other.ProjectId}]")!.GetAttribute("aria-current"));
        Assert.Contains("Board", filtered.QuerySelector("[data-testid=needs-you-project-all]")!.Parent!.TextContent);

        var grouped = await RenderAsync("/needs-you?group=project");
        Assert.Equal(["project-" + feature.ProjectId, "project-" + other.ProjectId],
            grouped.QuerySelectorAll("section.project-group > h2").Select(s => s.Id));
        Assert.Equal(["stuck", "review", "blocked"],
            grouped.QuerySelectorAll("section.project-group section > h2").Select(s => s.Id!.Split('-')[0]));
        Assert.Equal(3, grouped.QuerySelectorAll("article").Length);
        Assert.Contains("Show urgency groups", grouped.QuerySelector("[data-testid=needs-you-group-toggle]")!.TextContent);

        var unknown = await RenderAsync("/needs-you?project=999999");
        Assert.Empty(unknown.QuerySelectorAll("article"));
        Assert.Contains("Nothing in this project needs you.", unknown.Body!.TextContent);
        Assert.Equal("/needs-you", unknown.QuerySelector(".panel a")!.GetAttribute("href"));
    }

    [Theory]
    [InlineData("The baseline failed. All 6 fixtures and 1,296 extra combinations passed on the final revision.", "review")]
    [InlineData("The baseline failed. 6 fixtures passed on the final revision", "review")]
    [InlineData("The baseline failed; all 6 fixtures passed", "review")]
    [InlineData("The baseline failed; baseline passed", "review")]
    [InlineData("The baseline failed; the candidate run passed", "review")]
    [InlineData("The baseline failed then passed", "review")]
    [InlineData("The baseline failed as expected; final checks passed", "review")]
    [InlineData("Expected baseline failure. Final checks passed", "review")]
    [InlineData("baseline · expected-failure · exit 1; final checks passed", "review")]
    [InlineData("baseline · expected-failure · exit 1", "stuck")]
    [InlineData("The baseline failed; lint passed", "stuck")]
    [InlineData("The baseline failed as expected; lint passed", "stuck")]
    [InlineData("The baseline failed as expected; lint checks passed", "stuck")]
    [InlineData("The baseline failed as expected; passed", "stuck")]
    [InlineData("The baseline failed as expected", "stuck")]
    [InlineData("Final checks passed; the baseline failed", "stuck")]
    [InlineData("Build failed; the baseline failed as expected; final checks passed", "stuck")]
    public async Task RankedBaselineRequiresLaterPassAndPreservesOtherFailures(string checks, string kind)
    {
        var card = Card(WorkStatus.Review);
        await ReportAsync(card, checks);
        var item = Assert.Single((await Read()).Items);
        Assert.Equal(kind, item.ReasonKind);
        if (kind == "review") Assert.Contains("passed", item.Reason);
    }

    [Fact]
    public async Task RankedReviewSkipsOverrideAuditsBeforeSelectingVerification()
    {
        var card = Card(WorkStatus.Review);
        card.Comments.Add(new() { Type = CommentType.Verification, CreatedAt = Now,
            Text = TaskReadinessEvaluator.ReadinessOverrideCommentPrefix + " missing plan" });
        card.Comments.Add(new() { Type = CommentType.Verification, CreatedAt = Now.AddMinutes(1),
            Text = TaskReadinessEvaluator.DoneOverrideCommentPrefix + " missing checks" });
        Assert.Empty((await Read()).Items);

        var checks = new TaskComment { Type = CommentType.Verification, CreatedAt = Now.AddHours(-1),
            Text = "Integration tests passed" };
        card.Comments.Add(checks);
        var item = Assert.Single((await Read()).Items);
        Assert.Equal("review", item.ReasonKind);
        Assert.Contains(checks.Text, item.Reason);
        Assert.EndsWith($"#verification-{checks.Id}", item.ActionUrl);
    }

    [Fact]
    public async Task RankedVerificationOpensLatestCommentUntilHumanApproval()
    {
        var card = Card(WorkStatus.Review);
        card.Comments.Add(new() { Type = CommentType.Verification, Text = "Old run", CreatedAt = Now.AddDays(-1) });
        var latest = new TaskComment { Type = CommentType.Verification, CreatedAt = Now,
            Text = new string('x', 500) + " 3,270 passed, no skipped or failed tests. Human acceptance is pending." };
        card.Comments.Add(latest);
        var item = Assert.Single((await Read()).Items);
        Assert.Equal("review", item.ReasonKind);
        Assert.Contains("Waiting for your review/acceptance", item.Reason);
        Assert.Contains("3,270 passed", item.Reason);
        Assert.Contains("Human acceptance is pending", item.Reason);
        Assert.Equal(Now, item.Since);
        Assert.EndsWith($"#verification-{latest.Id}", item.ActionUrl);

        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var source = new Uri("http://localhost" + item.ActionUrl).Fragment[1..];
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["TaskId"] = card.Id, ["Source"] = source });
            var root = await renderer.RenderComponentAsync<KanbanFlow.Components.Shared.CardCheckSource>(parameters);
            return root.ToHtmlString();
        });
        var doc = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        Assert.Contains(latest.Text, doc.GetElementById(source)!.TextContent);

        db.FleetCardPipelines.Add(new() { TaskId = card.Id, ProjectId = feature.ProjectId, Stage = "review",
            ReviewRecorded = true, ReviewVerdict = "approved", Reviewer = "Joel" });
        Assert.Empty((await Read()).Items);
    }

    [Fact]
    public async Task RankedAcceptedEvidenceClearsPendingReview()
    {
        var card = Card(WorkStatus.Review);
        var work = await ReportAsync(card, "3,270 passed. Human acceptance is pending.");
        Assert.Equal("review", Assert.Single((await Read()).Items).ReasonKind);
        work.Evidence.Single().AcceptedAt = Now;
        work.Evidence.Single().AcceptedBy = "Joel";
        Assert.Empty((await Read()).Items);
    }

    [Fact]
    public async Task RankedStaleAcceptanceDoesNotHideReplacementPullOrNewVerification()
    {
        var card = Card(WorkStatus.Done);
        var work = await ReportAsync(card, "Tests passed.");
        db.SaveChanges();
        work.Evidence.Single().AcceptedAt = Now;
        work.Evidence.Single().AcceptedBy = "Joel";
        db.SaveChanges();

        work.SpecificationVersion++;
        card.Status = WorkStatus.Review;
        card.Attachments.Add(new() { SourceUrl = Pr });
        Assert.True(Assert.Single((await Read()).Items).IsPullReview);

        var comment = new TaskComment { Type = CommentType.Verification, CreatedAt = Now.AddMinutes(1),
            Text = "Revised checks passed." };
        card.Comments.Add(comment);
        var item = Assert.Single((await Read()).Items);
        Assert.StartsWith("Waiting for your review/acceptance", item.Reason);
        Assert.EndsWith($"#verification-{comment.Id}", item.ActionUrl);
    }

    [Fact]
    public async Task RankedCurrentAcceptanceOnlyYieldsToLaterPendingVerification()
    {
        var card = Card(WorkStatus.Review);
        var work = await ReportAsync(card, "Tests passed.");
        db.SaveChanges();
        work.Evidence.Single().AcceptedAt = Now.AddMinutes(1);
        work.Evidence.Single().AcceptedBy = "Joel";
        const string pending = "Human acceptance is pending.";
        card.Comments.Add(new() { Type = CommentType.Verification, CreatedAt = Now.AddMinutes(1), Text = pending });
        Assert.Empty((await Read()).Items);
        card.Comments.Add(new() { Type = CommentType.Verification, CreatedAt = Now.AddMinutes(2), Text = "Acceptance recorded." });
        Assert.Empty((await Read()).Items);
        card.Comments.Add(new() { Type = CommentType.Verification, CreatedAt = Now.AddMinutes(3), Text = pending });
        var item = Assert.Single((await Read()).Items);
        Assert.StartsWith("Waiting for your review/acceptance", item.Reason);
        Assert.Equal(Now.AddMinutes(3), item.Since);
    }

    [Fact]
    public async Task RankedSeverityPrecedesAgeAndGroupsOnlyPulls()
    {
        var pr = Card(WorkStatus.Review, 100);
        pr.Attachments.Add(new() { SourceUrl = Pr });
        var second = Card(WorkStatus.Review, 150);
        second.Attachments.Add(new() { SourceUrl = Pr + "3" });
        var review = Card(WorkStatus.Review);
        review.Comments.Add(new() { Type = CommentType.Verification, Text = "Human acceptance is pending.", CreatedAt = Now.AddHours(-5) });
        var deploy = Card(WorkStatus.Review);
        deploy.Attachments.Add(new TaskAttachment { SourceUrl = "https://github.com/org/repo/pull/738" });
        db.FleetCardPipelines.Add(new() { TaskId = deploy.Id, ProjectId = feature.ProjectId, Stage = "deploy", UpdatedAt = Now.AddHours(-1) });
        var stuck = Card();
        stuck.LeaseExpiresAt = Now;
        var inbox = await Read();
        Assert.Equal([stuck.Id, deploy.Id, review.Id, second.Id, pr.Id], inbox.Items.Select(i => i.TaskId));
        Assert.EndsWith("#deploy-approval", inbox.Items[1].ActionUrl);
        Assert.Equal(5, inbox.OwnerCount);
        Assert.Equal(3, inbox.CountsByKind["review"]);
        var doc = await RenderAsync("/needs-you");
        Assert.Contains("Sorted by urgency", doc.Body!.TextContent);
        Assert.Contains("5", doc.QuerySelector("h1")!.TextContent);
        var group = Assert.Single(doc.QuerySelectorAll("details:not([open])"));
        Assert.Contains("2 pull requests need your review", group.QuerySelector("summary")!.TextContent);
        Assert.Equal(2, group.QuerySelectorAll("article.review").Length);
        Assert.Equal(["stuck", "deploy", "review"], doc.QuerySelectorAll("section > h2").Select(s => s.Id));
        Assert.All(doc.QuerySelectorAll("article"), row => Assert.Single(row.QuerySelectorAll("a.action")));
    }

    private async Task<AngleSharp.Dom.IDocument> RenderAsync(string path)
    {
        var nav = new InboxNavigation(path);
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<NavigationManager>(nav)
            .AddSupplyValueFromQueryProvider()
            .AddSingleton<TimeProvider>(new Clock())
            .AddSingleton(new NeedsYouService(factory, new Clock(), new ConfigurationManager()))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<KanbanFlow.Components.Pages.NeedsYou>();
            return root.ToHtmlString();
        });
        return new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
    }

    [Fact]
    public async Task PhoneNavigationRendersLabelsWithoutResponsiveHiding()
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new NeedsYouService(factory, new Clock(), new ConfigurationManager()))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<KanbanFlow.Components.Layout.NavMenu>()).ToHtmlString());
        var doc = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        foreach (var label in new[] { "Fleet", "Ideas", "Graph", "People", "Settings" })
        {
            var link = Assert.Single(doc.QuerySelectorAll("nav a"), a => a.TextContent.Trim() == label);
            Assert.Null(link.QuerySelector(".d-none, [hidden], .visually-hidden"));
        }
    }

    [Fact]
    public void PageAndNavigationExposeTheInboxAccessibly()
    {
        var page = RepositorySource.Read("src/KanbanFlow/Components/Pages/NeedsYou.razor");
        var css = RepositorySource.Read("src/KanbanFlow/Components/Pages/NeedsYou.razor.css");
        var nav = RepositorySource.Read("src/KanbanFlow/Components/Layout/NavMenu.razor");
        Assert.Contains("Nothing needs you. The fleet is on it.", page);
        Assert.Contains("href=\"@item.ActionUrl\"", page);
        Assert.Contains(".action:focus-visible", css);
        Assert.Contains("href=\"/needs-you\"", nav);
        Assert.Contains("@if (count > 0)", nav);
        Assert.Contains("bg-warning", nav);
        Assert.Contains(".OwnerCount", nav);
        Assert.Contains("<summary>Clean up", page);
        Assert.Contains("Filter by project", page);
        Assert.Contains("group=project", page);
        Assert.Contains("ForProject", RepositorySource.Read("src/KanbanFlow/Services/NeedsYouService.cs"));
    }
}
