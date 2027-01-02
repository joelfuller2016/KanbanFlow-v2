using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public sealed class FleetBotReportTests
{
    private static readonly Dictionary<(string Role, string Phase), string> ExpectedNext = new()
    {
        [("build", "claimed")] = "Read the brief",
        [("build", "brief-read")] = "Start the work",
        [("build", "working")] = "Run tests, then open a PR",
        [("build", "tests")] = "Open the PR",
        [("build", "pr-opened")] = "Hand off to review",
        [("build", "handoff")] = "Wait for review",
        [("build", "review")] = "Wait for the review result",
        [("build", "qa")] = "Wait for QA",
        [("build", "merge")] = "Wait for merge",
        [("build", "deploy")] = "Wait for deploy",
        [("build", "stalled")] = "Resume the current step",
        [("review", "claimed")] = "Read the brief",
        [("review", "brief-read")] = "Read the diff",
        [("review", "working")] = "Finish the review",
        [("review", "tests")] = "Finish the review",
        [("review", "pr-opened")] = "Record the review",
        [("review", "handoff")] = "Hand off to QA",
        [("review", "review")] = "Approve it or send it back to Build with notes",
        [("review", "qa")] = "Wait for QA",
        [("review", "merge")] = "Wait for merge",
        [("review", "deploy")] = "Wait for deploy",
        [("review", "stalled")] = "Resume the review",
        [("qa", "claimed")] = "Read the brief",
        [("qa", "brief-read")] = "Open the TEST board",
        [("qa", "working")] = "Run the QA checks",
        [("qa", "tests")] = "Record the QA result",
        [("qa", "pr-opened")] = "Continue QA",
        [("qa", "handoff")] = "Hand off to Ship",
        [("qa", "review")] = "Continue QA",
        [("qa", "qa")] = "Pass it to Ship, or send it back with the failed step",
        [("qa", "merge")] = "Wait for merge",
        [("qa", "deploy")] = "Wait for deploy",
        [("qa", "stalled")] = "Resume QA",
        [("deploy", "claimed")] = "Read the brief",
        [("deploy", "brief-read")] = "Start the deploy",
        [("deploy", "working")] = "Wait for the Hub deploy to finish",
        [("deploy", "tests")] = "Run the live checks",
        [("deploy", "pr-opened")] = "Continue the deploy",
        [("deploy", "handoff")] = "Finish shipping",
        [("deploy", "review")] = "Continue the deploy",
        [("deploy", "qa")] = "Continue the deploy",
        [("deploy", "merge")] = "Deploy the merge",
        [("deploy", "deploy")] = "Run the live checks on TEST",
        [("deploy", "stalled")] = "Resume the deploy"
    };

    public static TheoryData<string, string> RolePhaseCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var role in FleetNextStep.Roles)
            foreach (var phase in FleetNextStep.Phases)
                data.Add(role, phase);
        return data;
    }

    [Theory]
    [MemberData(nameof(RolePhaseCases))]
    public void NextTableCoversEveryPhaseAndRole(string role, string phase)
    {
        Assert.Equal(ExpectedNext[(role, phase)], FleetNextStep.Next(role, phase));
        Assert.Equal(ExpectedNext[(role, phase)], FleetNextStep.Next(role switch
        {
            "build" => "dev",
            "review" => "reviewer",
            "qa" => "qa",
            "deploy" => "deployer",
            _ => role
        }, phase));
    }

    [Fact]
    public void PlanTimesUseTheFixedClockAndLeaseExpiry()
    {
        var now = DateTime.Parse("2027-01-02T14:00:00Z").ToUniversalTime();
        var expiry = DateTime.Parse("2027-01-02T14:20:00Z").ToUniversalTime();
        var clock = FleetNextStep.LocalClock(expiry, TimeZoneInfo.Utc);

        var requeue = FleetNextStep.Plan(now, now.AddMinutes(-3), expiry, 3617, false, false, 0, 2, TimeZoneInfo.Utc);
        Assert.Equal($"Requeues at {clock}", requeue.Text);
        Assert.Equal(expiry, requeue.At);

        var fresh = FleetNextStep.Plan(now, now.AddMinutes(-2), expiry, 3617, false, false, 0, 2, TimeZoneInfo.Utc);
        Assert.Null(fresh.Text);
        Assert.Null(fresh.At);

        var retry = FleetNextStep.Plan(now, now, expiry, 3617, false, true, 1, 2, TimeZoneInfo.Utc);
        Assert.Equal($"Retries at {clock}", retry.Text);
        Assert.Equal(expiry, retry.At);

        var blocked = FleetNextStep.Plan(now, now, expiry, 3617, false, true, 2, 2, TimeZoneInfo.Utc);
        Assert.Equal($"Marks blocked at {clock}, asks orchestrator", blocked.Text);

        var moved = FleetNextStep.Plan(now, now, expiry, 3617, true, true, 0, 2, TimeZoneInfo.Utc);
        Assert.Equal($"Moves #3617 to the next free bot at {clock}", moved.Text);
        Assert.Equal("2:20 PM", clock);
    }

    [Fact]
    public void NowPrefersDetailThenStatusNoteThenPhaseAndTruncatesAtEighty()
    {
        Assert.Equal("running npm test", FleetBotText.Now("running npm test", "Wrote the cache", "working"));
        Assert.Equal("Wrote the cache", FleetBotText.Now("  ", "Wrote the cache", "working"));
        Assert.Equal("Working", FleetBotText.Now(null, null, "working"));
        Assert.Null(FleetBotText.Now(null, null, null));

        var detail = new string('a', 81);
        var now = FleetBotText.Now(detail, "ignored", "working");
        Assert.Equal(80, now!.Length);
        Assert.EndsWith("…", now);
        Assert.Equal(new string('a', 79) + "…", now);
        Assert.Equal(new string('b', 80), FleetBotText.Now(new string('b', 80), null, "working"));
    }

    [Fact]
    public async Task ActiveLaneReportsNowNextAndPlanFromStoredState()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new Clock { Now = DateTimeOffset.Parse("2027-01-02T14:00:00Z") };
        int taskId;
        int leaseId;
        await using (var db = factory.CreateDbContext())
        {
            var task = new TaskItem
            {
                Name = "Lanes write status",
                StallRetryCount = 0,
                Feature = new Feature { Name = "Build", Project = new Project { Name = "App" } }
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
            var lease = new FleetTaskLease
            {
                TaskId = taskId, MachineId = "pc:Desk", LaneId = "codex-3", Provider = "Codex",
                AcquiredAt = clock.Now.AddHours(-1).UtcDateTime, HeartbeatAt = clock.Now.UtcDateTime,
                ExpiresAt = clock.Now.AddMinutes(20).UtcDateTime
            };
            db.FleetTaskLeases.Add(lease);
            await db.SaveChangesAsync();
            leaseId = lease.Id;
            db.FleetPhaseEvents.Add(new FleetPhaseEvent
            {
                TaskId = taskId, MachineId = "pc:Desk", LaneId = "codex-3", LeaseId = leaseId,
                Phase = "working", Detail = "Writing the test that proves the card step updates live",
                OccurredAt = clock.Now.UtcDateTime, ReceivedAt = clock.Now.UtcDateTime
            });
            db.FleetCardEvents.Add(new FleetCardEvent
            {
                TaskId = taskId, Kind = FleetCardEventKinds.Status, Actor = "codex-3",
                Message = "Changed how a lane reports its step", CreatedAt = clock.Now.UtcDateTime
            });
            db.FleetCardPipelines.Add(new FleetCardPipeline { TaskId = taskId, ProjectId = task.Feature.ProjectId, Stage = "build" });
            await db.SaveChangesAsync();
        }

        var store = new FleetPhaseEventStore(factory, clock);
        var lane = await store.GetLaneAsync("pc:Desk", "codex-3");
        Assert.Equal("Writing the test that proves the card step updates live", lane.Now);
        Assert.Equal("Run tests, then open a PR", lane.Next);
        Assert.Null(lane.Plan);

        await using (var db = factory.CreateDbContext())
        {
            var lease = await db.FleetTaskLeases.SingleAsync();
            lease.HeartbeatAt = clock.Now.AddMinutes(-3).UtcDateTime;
            var phase = await db.FleetPhaseEvents.SingleAsync();
            phase.Detail = null;
            await db.SaveChangesAsync();
        }

        lane = await store.GetLaneAsync("pc:Desk", "codex-3");
        Assert.Equal("Changed how a lane reports its step", lane.Now);
        var expiry = clock.Now.AddMinutes(20).UtcDateTime;
        Assert.Equal($"Requeues at {FleetNextStep.LocalClock(expiry)}", lane.Plan);
        Assert.Equal(expiry, lane.PlanAt);
    }

    [Fact]
    public async Task LiveComposerAddsBotFieldsWithoutDroppingLaneFields()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new Clock { Now = DateTimeOffset.Parse("2027-01-02T14:00:00Z") };
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var task = new TaskItem
            {
                Name = "QA chip", StallRetryCount = 2,
                Feature = new Feature { Name = "QA", Project = new Project { Name = "App" } }
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
            db.FleetCardPipelines.Add(new FleetCardPipeline { TaskId = taskId, ProjectId = task.Feature.ProjectId, Stage = "qa" });
            db.FleetPhaseEvents.Add(new FleetPhaseEvent
            {
                TaskId = taskId, MachineId = "pc:TDesk", LaneId = "tdesk-qa-1", LeaseId = 9,
                Phase = "qa", Detail = new string('q', 81),
                OccurredAt = clock.Now.UtcDateTime, ReceivedAt = clock.Now.UtcDateTime
            });
            await db.SaveChangesAsync();
        }

        var expires = clock.Now.AddMinutes(20);
        var live = new FleetLiveSnapshot(clock.Now, true,
        [
            new FleetLiveMachine("pc:TDesk", "TDesk", "pc", "online", true, clock.Now,
                [new FleetLane("tdesk-qa-1", "stalled", Provider: "codex", Source: "worker", CardId: taskId,
                    LeaseId: 9, Phase: "qa", HeartbeatAt: clock.Now, Role: "qa", Error: "TEST site down")],
                [], [], [],
                [new FleetTaskLeaseView(9, taskId, 1, "pc:TDesk", "tdesk-qa-1", "codex", 600,
                    clock.Now.AddMinutes(-2).UtcDateTime, clock.Now.UtcDateTime, expires.UtcDateTime)],
                [], ["qa"], null, "online", clock.Now)
        ]);
        var composer = new FleetLiveComposer(new FleetHeartbeatStore(factory, clock, new()),
            new AzureVmDiscovery(new FleetWorkerOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AzureVmDiscovery>.Instance),
            clock, factory, new FleetWorkerOptions());
        var annotated = await composer.WithBotReportsAsync(live, default);
        var lane = Assert.Single(Assert.Single(annotated.Machines).Lanes);
        Assert.Equal("tdesk-qa-1", lane.Name);
        Assert.Equal("stalled", lane.State);
        Assert.Equal(taskId, lane.CardId);
        Assert.Equal("qa", lane.Phase);
        Assert.Equal(80, lane.Now!.Length);
        Assert.EndsWith("…", lane.Now);
        Assert.Equal("Pass it to Ship, or send it back with the failed step", lane.Next);
        Assert.Equal($"Marks blocked at {FleetNextStep.LocalClock(expires.UtcDateTime)}, asks orchestrator", lane.Plan);
        Assert.Equal(expires, lane.PlanAt);
    }

    [Fact]
    public async Task LiveComposerUsesTheLaneClaimWhenASupersededLeaseIsStillListed()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new Clock { Now = DateTimeOffset.Parse("2027-01-02T14:00:00Z") };
        int currentId;
        int priorId;
        await using (var db = factory.CreateDbContext())
        {
            var feature = new Feature { Name = "Build", Project = new Project { Name = "App" } };
            var prior = new TaskItem { Name = "Old card", StallRetryCount = 2, Feature = feature };
            var current = new TaskItem { Name = "New card", StallRetryCount = 0, Feature = feature };
            db.Tasks.AddRange(prior, current);
            await db.SaveChangesAsync();
            priorId = prior.Id;
            currentId = current.Id;
            db.FleetCardPipelines.AddRange(
                new FleetCardPipeline { TaskId = priorId, ProjectId = feature.ProjectId, Stage = "build" },
                new FleetCardPipeline { TaskId = currentId, ProjectId = feature.ProjectId, Stage = "qa" });
            db.FleetPhaseEvents.AddRange(
                new FleetPhaseEvent
                {
                    TaskId = priorId, MachineId = "pc:TDesk", LaneId = "codex-3", LeaseId = 1,
                    Phase = "working", Detail = "Old card detail",
                    OccurredAt = clock.Now.UtcDateTime, ReceivedAt = clock.Now.UtcDateTime
                },
                new FleetPhaseEvent
                {
                    TaskId = currentId, MachineId = "pc:TDesk", LaneId = "codex-3", LeaseId = 2,
                    Phase = "qa", Detail = "Clicking through Done cards on TEST",
                    OccurredAt = clock.Now.UtcDateTime, ReceivedAt = clock.Now.UtcDateTime
                });
            await db.SaveChangesAsync();
        }

        var expires = clock.Now.AddMinutes(20).UtcDateTime;
        var live = new FleetLiveSnapshot(clock.Now, true,
        [
            new FleetLiveMachine("pc:TDesk", "TDesk", "pc", "online", true, clock.Now,
                [new FleetLane("codex-3", "working", Provider: "codex", Source: "worker", CardId: currentId,
                    LeaseId: 2, Phase: "qa", HeartbeatAt: clock.Now, Role: "qa")],
                [], [], [],
                [
                    new FleetTaskLeaseView(1, priorId, 1, "pc:TDesk", "codex-3", "codex", 600,
                        clock.Now.AddHours(-1).UtcDateTime, clock.Now.AddMinutes(-3).UtcDateTime, expires),
                    new FleetTaskLeaseView(2, currentId, 1, "pc:TDesk", "codex-3", "codex", 600,
                        clock.Now.UtcDateTime, clock.Now.UtcDateTime, expires)
                ],
                [], ["qa"], null, "online", clock.Now)
        ]);
        var composer = new FleetLiveComposer(new FleetHeartbeatStore(factory, clock, new()),
            new AzureVmDiscovery(new FleetWorkerOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AzureVmDiscovery>.Instance),
            clock, factory, new FleetWorkerOptions());
        var lane = Assert.Single(Assert.Single((await composer.WithBotReportsAsync(live, default)).Machines).Lanes);
        Assert.Equal("Clicking through Done cards on TEST", lane.Now);
        Assert.Equal("Pass it to Ship, or send it back with the failed step", lane.Next);
        Assert.Null(lane.Plan);
    }

    [Fact]
    public async Task LanePlanUsesTheLeaseHeartbeatAndWorkerPhaseWhenNoPhaseEventExists()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new Clock { Now = DateTimeOffset.Parse("2027-01-02T14:00:00Z") };
        int taskId;
        int leaseId;
        await using (var db = factory.CreateDbContext())
        {
            var task = new TaskItem
            {
                Name = "Heartbeat only",
                Feature = new Feature { Name = "Build", Project = new Project { Name = "App" } }
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
            var lease = new FleetTaskLease
            {
                TaskId = taskId, MachineId = "pc:Desk", LaneId = "codex-3", Provider = "Codex",
                AcquiredAt = clock.Now.AddHours(-1).UtcDateTime,
                HeartbeatAt = clock.Now.AddMinutes(-3).UtcDateTime,
                ExpiresAt = clock.Now.AddMinutes(20).UtcDateTime
            };
            db.FleetTaskLeases.Add(lease);
            db.FleetCardPipelines.Add(new FleetCardPipeline { TaskId = taskId, ProjectId = task.Feature.ProjectId, Stage = "build" });
            await db.SaveChangesAsync();
            leaseId = lease.Id;
        }

        var beats = new FleetHeartbeatStore(factory, clock, new());
        await beats.RecordAsync(new("Desk", null, null, null, null, null, null, null, null, null, null, null,
            Lanes: System.Text.Json.JsonSerializer.SerializeToElement(new[]
            {
                new { laneId = "codex-3", state = "working", cardId = taskId, leaseId, role = "dev", phase = "tests" }
            })), default);
        var lane = await new FleetPhaseEventStore(factory, clock, beats).GetLaneAsync("pc:Desk", "codex-3");
        Assert.Equal("Tests", lane.Now);
        Assert.Equal("Open the PR", lane.Next);
        var expiry = clock.Now.AddMinutes(20).UtcDateTime;
        Assert.Equal($"Requeues at {FleetNextStep.LocalClock(expiry)}", lane.Plan);
        Assert.Equal(expiry, lane.PlanAt);
    }

    [Fact]
    public async Task NewestStatusNoteAndPhaseWinWhenSeveralAreStored()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new Clock { Now = DateTimeOffset.Parse("2027-01-02T14:00:00Z") };
        int taskId;
        int leaseId;
        await using (var db = factory.CreateDbContext())
        {
            var task = new TaskItem
            {
                Name = "Several notes",
                Feature = new Feature { Name = "Build", Project = new Project { Name = "App" } }
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;
            var lease = new FleetTaskLease
            {
                TaskId = taskId, MachineId = "pc:Desk", LaneId = "codex-3", Provider = "Codex",
                AcquiredAt = clock.Now.AddHours(-1).UtcDateTime, HeartbeatAt = clock.Now.UtcDateTime,
                ExpiresAt = clock.Now.AddMinutes(20).UtcDateTime
            };
            db.FleetTaskLeases.Add(lease);
            await db.SaveChangesAsync();
            leaseId = lease.Id;
            db.FleetPhaseEvents.AddRange(
                new FleetPhaseEvent
                {
                    TaskId = taskId, MachineId = "pc:Desk", LaneId = "codex-3", LeaseId = leaseId,
                    Phase = "working", Detail = "Older working detail",
                    OccurredAt = clock.Now.AddMinutes(-5).UtcDateTime, ReceivedAt = clock.Now.AddMinutes(-5).UtcDateTime
                },
                new FleetPhaseEvent
                {
                    TaskId = taskId, MachineId = "pc:Desk", LaneId = "codex-3", LeaseId = leaseId,
                    Phase = "tests", Detail = "Newest tests detail",
                    OccurredAt = clock.Now.UtcDateTime, ReceivedAt = clock.Now.UtcDateTime
                });
            db.FleetCardEvents.AddRange(
                new FleetCardEvent
                {
                    TaskId = taskId, Kind = FleetCardEventKinds.Status, Actor = "codex-3",
                    Message = "Older status note", CreatedAt = clock.Now.AddMinutes(-4).UtcDateTime
                },
                new FleetCardEvent
                {
                    TaskId = taskId, Kind = FleetCardEventKinds.Claimed, Actor = "codex-3",
                    Message = "Claimed the card", CreatedAt = clock.Now.AddMinutes(-3).UtcDateTime
                },
                new FleetCardEvent
                {
                    TaskId = taskId, Kind = FleetCardEventKinds.Status, Actor = "codex-3",
                    Message = "Newest status note", CreatedAt = clock.Now.UtcDateTime
                });
            db.FleetCardPipelines.Add(new FleetCardPipeline { TaskId = taskId, ProjectId = task.Feature.ProjectId, Stage = "build" });
            await db.SaveChangesAsync();
        }

        var store = new FleetPhaseEventStore(factory, clock);
        var lane = await store.GetLaneAsync("pc:Desk", "codex-3");
        Assert.Equal("Newest tests detail", lane.Now);
        Assert.Equal("Open the PR", lane.Next);

        await using (var db = factory.CreateDbContext())
        {
            foreach (var phase in db.FleetPhaseEvents) phase.Detail = null;
            await db.SaveChangesAsync();
        }

        lane = await store.GetLaneAsync("pc:Desk", "codex-3");
        Assert.Equal("Newest status note", lane.Now);

        var live = new FleetLiveSnapshot(clock.Now, true,
        [
            new FleetLiveMachine("pc:Desk", "Desk", "pc", "online", true, clock.Now,
                [new FleetLane("codex-3", "working", Provider: "codex", Source: "worker", CardId: taskId,
                    LeaseId: leaseId, Phase: "tests", HeartbeatAt: clock.Now, Role: "dev")],
                [], [], [],
                [new FleetTaskLeaseView(leaseId, taskId, 1, "pc:Desk", "codex-3", "codex", 600,
                    clock.Now.AddHours(-1).UtcDateTime, clock.Now.UtcDateTime, clock.Now.AddMinutes(20).UtcDateTime)],
                [], ["dev"], null, "online", clock.Now)
        ]);
        var composer = new FleetLiveComposer(new FleetHeartbeatStore(factory, clock, new()),
            new AzureVmDiscovery(new FleetWorkerOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AzureVmDiscovery>.Instance),
            clock, factory, new FleetWorkerOptions());
        var liveLane = Assert.Single(Assert.Single((await composer.WithBotReportsAsync(live, default)).Machines).Lanes);
        Assert.Equal("Newest status note", liveLane.Now);
        Assert.Equal("Open the PR", liveLane.Next);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
