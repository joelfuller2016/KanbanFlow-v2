using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class FleetPhaseTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T12:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock clock = new();
    private readonly SqliteFileTestFactory factory = new();
    private readonly FleetPhaseEventStore store;
    private readonly int taskId;
    private const string Pc = "pc:Desk";
    private const string Bot = "codex-3";

    public FleetPhaseTests()
    {
        store = new(factory, clock);
        using var db = factory.CreateDbContext();
        FleetPhaseEventSchema.EnsureSchema(db);
        var task = new TaskItem { Name = "Test journey", Feature = new Feature
            { Name = "Build", Project = new Project { Name = "App" } } };
        db.Tasks.Add(task);
        db.SaveChanges();
        taskId = task.Id;
        db.FleetTaskLeases.Add(new()
        {
            TaskId = taskId, MachineId = Pc, LaneId = Bot, Provider = "Codex",
            AcquiredAt = clock.Now.AddHours(-1).UtcDateTime, HeartbeatAt = clock.Now.UtcDateTime,
            ExpiresAt = clock.Now.AddHours(1).UtcDateTime
        });
        db.SaveChanges();
    }

    public void Dispose() => factory.Dispose();

    private async Task<FleetPhaseEventStore> WithWorkerAsync(string state, int? cardId = null,
        int? leaseId = null, string? error = null)
    {
        var beats = new FleetHeartbeatStore(factory, clock, new());
        await beats.RecordAsync(new("Desk", null, null, null, null, null, null, null, null, null, null, null,
            Lanes: JsonSerializer.SerializeToElement(new[] { new { laneId = Bot, state, cardId, leaseId, error } })), default);
        return new(factory, clock, beats);
    }

    [Fact]
    public async Task UnleasedWorkerCardKeepsItsOwnProjectAndLastCardLink()
    {
        var last = await store.GetLaneAsync(Pc, Bot);
        await new FleetLeaseStore(factory, clock, new(factory)).ReleaseAsync(taskId, new(Pc, Bot));
        await using var db = factory.CreateDbContext();
        var current = new TaskItem { Name = "New card", Feature = new Feature
            { Name = "Feature", Project = new Project { Name = "Other" } } };
        db.Tasks.Add(current);
        await db.SaveChangesAsync();
        var phases = await WithWorkerAsync("working", current.Id);
        var status = await phases.GetLaneAsync(Pc, Bot);
        Assert.Equal(current.Feature.ProjectId, status.ProjectId);
        Assert.Equal(current.Name, status.Title);
        Assert.Equal(taskId, status.LastTaskId);
        Assert.Equal(last.ProjectId, status.LastProjectId);
        Assert.Equal("App", status.LastProjectName);
    }

    [Theory]
    [InlineData("idle", null, null)]
    [InlineData("working", 987, null)]
    [InlineData("working", null, 987)]
    public async Task ConflictingWorkerDoesNotInheritClaimHistory(string state, int? cardId, int? leaseId)
    {
        await store.RecordAsync(taskId, new(Pc, Bot, "stalled", "Previous run"));
        var phases = await WithWorkerAsync(state, cardId, leaseId);
        var status = await phases.GetLaneAsync(Pc, Bot);
        Assert.Equal(cardId, status.CurrentTaskId);
        Assert.Equal(leaseId, status.LeaseId);
        Assert.Null(status.AcquiredAt);
        Assert.Null(status.Phase);
        Assert.Empty(status.Events);
        Assert.Empty(await phases.GetStalledLanesAsync());
    }

    [Theory]
    [InlineData("error", "Build failed", "Build failed")]
    [InlineData("error", null, "Worker error")]
    [InlineData("stalled", "Waiting", "Waiting")]
    [InlineData("stalled", null, "Worker stalled")]
    public async Task ActiveWorkerDiagnosticsAppearInStalledLanes(string state, string? error, string expected)
    {
        var phases = await WithWorkerAsync(state, taskId, error: error);
        var status = Assert.Single(await phases.GetStalledLanesAsync());
        Assert.Equal(expected, state == "stalled" ? status.StalledReason : status.Error);
    }

    [Fact]
    public async Task StaleWorkerCannotHideNewClaimOrRestoreOldCardAfterRelease()
    {
        clock.Now = clock.Now.AddHours(-2);
        var phases = await WithWorkerAsync("error", 987, 654, "Old failure");
        clock.Now = clock.Now.AddHours(2);
        await store.RecordAsync(taskId, new(Pc, Bot, "stalled", "Needs input"));

        var lane = await phases.GetLaneAsync(Pc, Bot);
        Assert.Equal(taskId, lane.CurrentTaskId);
        Assert.Equal("stalled", Assert.Single(lane.Events).Phase);
        Assert.Null(lane.Error);
        Assert.Equal("Needs input", Assert.Single(await phases.GetStalledLanesAsync()).StalledReason);

        await new FleetLeaseStore(factory, clock, new(factory)).ReleaseAsync(taskId, new(Pc, Bot));
        var released = await phases.GetLaneAsync(Pc, Bot);
        Assert.Null(released.CurrentTaskId);
        Assert.Null(released.LeaseId);
        Assert.Null(released.Error);
        Assert.Equal(taskId, released.LastTaskId);
    }

    [Fact]
    public async Task OnlyNewestClaimPerLaneCanReportAStallEvenIfOlderClaimHeartbeatsLast()
    {
        await using var db = factory.CreateDbContext();
        var old = await db.Tasks.SingleAsync();
        old.WorkerBlocked = true;
        var current = new TaskItem { Name = "Current", FeatureId = old.FeatureId };
        db.Tasks.Add(current);
        await db.SaveChangesAsync();
        db.FleetTaskLeases.Add(new()
        {
            TaskId = current.Id, MachineId = "pc:desk", LaneId = "CODEX-3", Provider = "Codex",
            AcquiredAt = clock.Now.AddMinutes(-3).UtcDateTime, HeartbeatAt = clock.Now.AddMinutes(-1).UtcDateTime,
            ExpiresAt = clock.Now.AddHours(1).UtcDateTime
        });
        await db.SaveChangesAsync();

        Assert.Equal(current.Id, (await store.GetLaneAsync(Pc, Bot)).CurrentTaskId);
        Assert.Empty(await store.GetStalledLanesAsync());

        await store.RecordAsync(current.Id, new(Pc, Bot, "stalled", "Needs input"));
        var stalled = Assert.Single(await store.GetStalledLanesAsync());
        Assert.Equal(current.Id, stalled.CurrentTaskId);
        Assert.Equal("Needs input", stalled.StalledReason);
    }

    [Fact]
    public async Task WorkerClockIsIndependentOfLegacyTelemetryAndLeaseHeartbeats()
    {
        var beats = new FleetHeartbeatStore(factory, clock, new());
        var phases = new FleetPhaseEventStore(factory, clock, beats);
        var legacy = new FleetHeartbeatRequest("Desk", null, null, null, null, null, null, null, null, null, null, null);
        await phases.RecordAsync(taskId, new(Pc, Bot, "handoff", OccurredAt: clock.Now.AddMinutes(-4)));
        await beats.RecordAsync(legacy with { Lanes = JsonSerializer.SerializeToElement(new[]
        {
            new { laneId = Bot, state = "working", provider = "claude", lastActivityAt = clock.Now.AddSeconds(-65) }
        }) }, default);
        clock.Now = clock.Now.AddSeconds(10);
        await beats.RecordAsync(legacy, default);
        var status = await phases.GetLaneAsync(Pc, Bot);
        Assert.Equal("claude", status.Provider);
        Assert.Equal(clock.Now.AddSeconds(-10).UtcDateTime, status.HeartbeatAt);
        Assert.Equal("In Handoff for 4 min · last activity 75s ago", FleetLaneDrawerModel.Progress(status, clock.Now.UtcDateTime));
        Assert.Equal("In Handoff for 4 min · last activity 2 min ago", FleetLaneDrawerModel.Progress(status, clock.Now.AddSeconds(45).UtcDateTime));
        clock.Now = clock.Now.AddSeconds(111);
        var offline = Assert.Single(beats.WorkerLanes(Pc, clock.Now));
        Assert.True(offline.Stale);
        Assert.Equal("offline", offline.State);
    }

    [Fact]
    public async Task LaneSnapshotsAreBoundedAndOnlyReplacedBySupportedReports()
    {
        var beats = new FleetHeartbeatStore(factory, clock, new());
        var request = new FleetHeartbeatRequest("Desk", null, null, null, null, null, null, null, null, null, null, null,
            Lanes: JsonSerializer.SerializeToElement(
                Enumerable.Range(1, 33).Select(i => new { laneId = $"lane-{i}", state = "idle" })));
        await beats.RecordAsync(request, default);
        Assert.Equal(32, beats.WorkerLanes(Pc, clock.Now).Count);
        var empty = request with { Lanes = JsonSerializer.SerializeToElement(Array.Empty<object>()) };
        await beats.RecordAsync(empty with { LanesSchema = JsonSerializer.SerializeToElement(2) }, default);
        Assert.Equal(32, beats.WorkerLanes(Pc, clock.Now).Count);
        await beats.RecordAsync(empty, default);
        Assert.Empty(beats.WorkerLanes(Pc, clock.Now));
    }

    [Fact]
    public async Task InvalidReportsDoNotChangeHistory()
    {
        foreach (var write in new FleetPhaseWrite[]
        {
            new(Pc, Bot, "done"), new(Pc, Bot, "stalled", "  "), new(Pc, Bot, "qa", Detail: new string('x', 501)),
            new("pc:Other", Bot, "stalled", "lost"), new(Pc, "other", "tests"),
            new(Pc, Bot, "claimed", OccurredAt: clock.Now.AddHours(-2))
        })
            await Assert.ThrowsAsync<ValidationException>(() => store.RecordAsync(taskId, write));
        Assert.Empty((await store.GetLaneAsync(Pc, Bot)).Events);
    }

    [Fact]
    public async Task RetryAndOutOfOrderReportsKeepContinuousPhaseTimeAndReadableHistory()
    {
        var report = new FleetPhaseWrite(Pc, Bot, "tests", Detail: "xUnit", OccurredAt: clock.Now.AddMinutes(-3));
        var first = await store.RecordAsync(taskId, report);
        var retry = await store.RecordAsync(taskId, report with { LaneId = "CODEX-3" });
        Assert.Equal(first.Id, retry.Id);
        await store.RecordAsync(taskId, report with { OccurredAt = clock.Now.AddMinutes(-1) });
        await store.RecordAsync(taskId, report with { Phase = "working", OccurredAt = clock.Now.AddMinutes(-4) });
        var lane = await store.GetLaneAsync(Pc, Bot);
        Assert.Equal("tests", lane.Phase);
        Assert.Equal(180L, lane.TimeInPhaseSeconds);
        Assert.Equal(clock.Now.UtcDateTime, lane.LastActivityAt);
        Assert.Equal(["working", "tests", "tests"], lane.Events.Select(e => e.Phase));
        var board = await new FleetCardEventStore(factory, clock, new TaskService(factory)).GetBoardAsync(taskId);
        Assert.True(board.HasActiveLease);
        Assert.Equal("Tests · xUnit", board.Events[^1].Message);
    }

    [Fact]
    public async Task LostLeaseAllowsOnlyRecentHolderStallAndKeepsNewClaimSeparate()
    {
        var old = await store.RecordAsync(taskId, new(Pc, Bot, "working"));
        var leases = new FleetLeaseStore(factory, clock, new(factory));
        await leases.ReleaseAsync(taskId, new(Pc, Bot));
        clock.Now = clock.Now.AddSeconds(10);
        await Assert.ThrowsAsync<ValidationException>(() => store.RecordAsync(taskId, new(Pc, Bot, "tests")));
        var stalled = await store.RecordAsync(taskId, new(Pc, Bot, "stalled", "lease lost"));
        Assert.Equal(old.LeaseId, stalled.LeaseId);
        var idle = await store.GetLaneAsync(Pc, Bot);
        Assert.Null(idle.CurrentTaskId);
        Assert.Equal(taskId, idle.LastTaskId);
        clock.Now = clock.Now.AddMinutes(6);
        await Assert.ThrowsAsync<ValidationException>(() => store.RecordAsync(taskId, new(Pc, Bot, "stalled", "late")));
        using var db = factory.CreateDbContext();
        db.FleetTaskLeases.Add(new() { MachineId = Pc, LaneId = Bot, TaskId = taskId,
            AcquiredAt = clock.Now.UtcDateTime, ExpiresAt = clock.Now.AddHours(1).UtcDateTime });
        await db.SaveChangesAsync();
        Assert.Empty((await store.GetLaneAsync(Pc, Bot)).Events);
    }

    [Fact]
    public async Task SameLaneReacquiringCardCannotInheritPreviousRunReports()
    {
        var old = await store.RecordAsync(taskId, new(Pc, Bot, "working"));
        await new FleetLeaseStore(factory, clock, new(factory)).ReleaseAsync(taskId, new(Pc, Bot));
        clock.Now = clock.Now.AddSeconds(10);
        using var db = factory.CreateDbContext();
        db.FleetTaskLeases.Add(new() { MachineId = Pc, LaneId = Bot, TaskId = taskId,
            AcquiredAt = clock.Now.UtcDateTime, HeartbeatAt = clock.Now.UtcDateTime,
            ExpiresAt = clock.Now.AddHours(1).UtcDateTime });
        await db.SaveChangesAsync();
        var current = (await store.GetLaneAsync(Pc, Bot)).LeaseId;
        Assert.NotEqual(old.LeaseId, current);
        await Assert.ThrowsAsync<ValidationException>(() =>
            store.RecordAsync(taskId, new(Pc, Bot, "tests", LeaseId: old.LeaseId)));
        var late = await store.RecordAsync(taskId, new(Pc, Bot, "stalled", "lost", LeaseId: old.LeaseId));
        Assert.Equal(old.LeaseId, late.LeaseId);
        await Assert.ThrowsAsync<ValidationException>(() =>
            store.RecordAsync(taskId, new(Pc, Bot, "stalled", "lost", LeaseId: -1)));
        await store.RecordAsync(taskId, new(Pc, Bot, "working", LeaseId: current));
        var lane = await store.GetLaneAsync(Pc, Bot);
        Assert.Null(lane.StalledReason);
        Assert.Equal(current, Assert.Single(lane.Events).LeaseId);
    }

    [Fact]
    public async Task HeartbeatTakesPriorityAndErrorsAreDiscoverable()
    {
        clock.Now = clock.Now.AddMinutes(5);
        Assert.Empty(await store.GetStalledLanesAsync());
        using var db = factory.CreateDbContext();
        db.Tasks.Single().WorkerBlocked = true;
        await db.SaveChangesAsync();
        Assert.NotNull(Assert.Single(await store.GetStalledLanesAsync()).Error);
        await store.RecordAsync(taskId, new(Pc, Bot, "stalled", "check disk"));
        Assert.Equal("check disk", (await store.GetLaneAsync(Pc, Bot)).StalledReason);
        clock.Now = clock.Now.AddSeconds(1);
        var lane = Assert.Single(await store.GetStalledLanesAsync());
        Assert.Contains("heartbeat", lane.StalledReason);
        Assert.StartsWith("/fleet?lane=codex-3", lane.Url);
    }

    [Fact]
    public void MedianRequiresFiveCompletedSamplesAndIgnoresRepeatedReports()
    {
        var rows = new List<FleetPhaseEvent>();
        foreach (var duration in new[] { 20, 10, 50, 60, 1000 })
        {
            FleetPhaseEvent Row(string phase, int seconds) => new()
            {
                TaskId = taskId, MachineId = Pc, LaneId = Bot, LeaseId = duration, Phase = phase,
                OccurredAt = clock.Now.AddSeconds(seconds).UtcDateTime
            };
            rows.AddRange([Row("working", 0), Row("working", 5), Row("tests", duration)]);
        }
        Assert.Empty(FleetPhaseEventStore.TypicalSeconds(rows.Take(12)));
        Assert.Equal(50, FleetPhaseEventStore.TypicalSeconds(rows)["working"]);
    }

    [Fact]
    public async Task RetryRejectsReplacedClaimEvenForSameBot()
    {
        using var services = new ServiceCollection()
            .AddSingleton(sp => new FleetWorkQueueStore(factory, clock, new(factory),
                new FleetHeartbeatStore(factory, clock, new()), sp)).BuildServiceProvider();
        var leases = new FleetLeaseStore(factory, clock, new(factory), services);
        using var db = factory.CreateDbContext();
        var current = await db.FleetTaskLeases.SingleAsync();
        db.FleetWorkQueueItems.Add(new()
        {
            ProjectId = db.Projects.Single().Id, TaskId = taskId, QueuedBy = "owner", Position = 3,
            Status = FleetWorkQueueStatuses.Dispatched, DispatchedLeaseId = current.Id,
            DispatchedMachineId = Pc, DispatchedLaneId = Bot
        });
        await db.SaveChangesAsync();
        var lane = await store.GetLaneAsync(Pc, Bot);
        Assert.True(lane.Queued);
        await Assert.ThrowsAsync<ValidationException>(() => leases.RollbackAsync(lane with { LeaseId = -1 }));
        Assert.Equal(lane.LeaseId, (await store.GetLaneAsync(Pc, Bot)).LeaseId);
        await leases.RollbackAsync(lane);
        Assert.Null((await store.GetLaneAsync(Pc, Bot)).CurrentTaskId);
        var restored = await db.FleetWorkQueueItems.AsNoTracking().SingleAsync();
        Assert.Equal(FleetWorkQueueStatuses.Queued, restored.Status);
        Assert.Equal(3, restored.Position);
    }

    [Theory]
    [InlineData("qa", "QA")]
    [InlineData("review", "Review")]
    [InlineData("deploy", "Deploy")]
    public async Task PipelineStageOwnsDrawerDuringTests(string stage, string label)
    {
        await PrepareDispatch(stage);
        var lane = await store.GetLaneAsync(Pc, Bot);
        var model = new FleetLaneDrawerModel(null!, null!, lane, clock.Now.UtcDateTime);
        Assert.Equal(label, model.Current);
        Assert.Equal("running tests", model.SubPhase);
        Assert.False(model.Reported("Building"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("handoff")]
    public async Task DirectLeaseDefaultsToBuildRegardlessOfPhase(string? phase)
    {
        if (phase != null) await store.RecordAsync(taskId, new(Pc, Bot, phase));
        var lane = await store.GetLaneAsync(Pc, Bot);
        var drawer = new FleetLaneDrawerModel(null!, null!, lane, clock.Now.UtcDateTime);
        Assert.Equal("Building", drawer.Current);
        Assert.True(lane.Work?.Held);
    }

    [Fact]
    public async Task DoneDirectLeaseOverridesWorkingPhaseInDetailAndDrawer()
    {
        await store.RecordAsync(taskId, new(Pc, Bot, "working"));
        using var db = factory.CreateDbContext();
        db.Tasks.Single().Status = WorkStatus.Done;
        await db.SaveChangesAsync();

        var board = await new FleetCardEventStore(factory, clock, new TaskService(factory)).GetBoardAsync(taskId);
        Assert.True(board.HasActiveLease);
        Assert.Equal("done", board.Stage);
        Assert.Equal("Done", board.Work?.Summary);
        Assert.False(board.Work?.Held);

        var lane = await store.GetLaneAsync(Pc, Bot);
        var drawer = new FleetLaneDrawerModel(null!, null!, lane, clock.Now.UtcDateTime);
        Assert.Equal("Done", drawer.Current);
        Assert.Null(drawer.SubPhase);
        Assert.False(lane.Work?.Held);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingDispatchReconciliationDoesNotKeepHolder(bool expired)
    {
        await PrepareDispatch("qa");
        if (expired) clock.Now = clock.Now.AddHours(1);
        else
        {
            using var db = factory.CreateDbContext();
            db.FleetTaskLeases.Remove(db.FleetTaskLeases.Single());
            await db.SaveChangesAsync();
        }
        var board = await new FleetCardEventStore(factory, clock, new TaskService(factory)).GetBoardAsync(taskId);
        Assert.Equal("dispatched", board.Status);
        Assert.False(board.HasActiveLease);
        Assert.False(board.Work?.Held);
        Assert.Null(board.Work?.Observation);
        Assert.Contains("Waiting for a bot", board.Work?.Next);
    }

    [Fact]
    public async Task OpenPanelRefreshesSharedSnapshotForSameTaskInstance()
    {
        var card = await PrepareDispatch("qa");
        await using var panel = new TaskDetailPanel();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(TaskDetailPanel);
        type.GetProperty("DbFactory", flags)!.SetValue(panel, factory);
        type.GetProperty("FleetEvents", flags)!.SetValue(panel, new FleetCardEventStore(factory, clock, new TaskService(factory)));
        async Task<FleetCardBoardView> Refresh()
        {
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["Task"] = card, ["IsOpen"] = true })
                .SetParameterProperties(panel);
            await (Task)type.GetMethod("OnParametersSetAsync", flags)!.Invoke(panel, null)!;
            var read = (Task<FleetCardBoardView>)type.GetField("fleetRead", flags)!.GetValue(panel)!;
            var board = await read;
            Assert.Same(board, type.GetField("fleetBoard", flags)!.GetValue(panel));
            return board;
        }

        Assert.Equal("tests", (await Refresh()).Work?.Phase);
        await store.RecordAsync(taskId, new(Pc, Bot, "working"));
        Assert.Equal("working", (await Refresh()).Work?.Phase);
        await new FleetLeaseStore(factory, clock, new(factory)).ReleaseAsync(taskId, new(Pc, Bot));
        Assert.False((await Refresh()).HasActiveLease);
    }

    private async Task<TaskItem> PrepareDispatch(string stage)
    {
        using var db = factory.CreateDbContext();
        var card = db.Tasks.Include(t => t.Feature).Single();
        card.Status = WorkStatus.Review;
        db.FleetCardPipelines.Add(new() { TaskId = taskId, ProjectId = card.Feature.ProjectId, Stage = stage });
        db.FleetWorkQueueItems.Add(new()
        {
            ProjectId = card.Feature.ProjectId, TaskId = taskId, QueuedBy = "owner", Position = 1,
            Status = "dispatched", Stage = stage, DispatchedLeaseId = db.FleetTaskLeases.Single().Id,
            DispatchedMachineId = Pc, DispatchedLaneId = Bot
        });
        await db.SaveChangesAsync();
        await store.RecordAsync(taskId, new(Pc, Bot, "tests"));
        return card;
    }

    [Theory]
    [InlineData("board")]
    [InlineData("queue")]
    [InlineData("header")]
    [InlineData("timeline")]
    [InlineData("ticket")]
    public async Task QaInReviewColumnShowsLiveWork(string surface)
    {
        var card = await PrepareDispatch("qa");
        var events = new FleetCardEventStore(factory, clock, new TaskService(factory));
        await using var services = new ServiceCollection().AddLogging().AddSingleton(events)
            .AddSingleton<IDbContextFactory<AppDbContext>>(factory).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        Task<string> Render<T>(Dictionary<string, object?> args) where T : IComponent =>
            renderer.Dispatcher.InvokeAsync(async () => WebUtility.HtmlDecode(
                (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(args))).ToHtmlString()));

        if (surface is "board" or "queue")
        {
            var beats = new FleetHeartbeatStore(factory, clock, new());
            var statuses = new FleetCardStatusService(factory, new(factory, clock, new(factory), beats, services),
                new(factory, clock, new(factory)), beats, clock);
            var status = (await statuses.ListAsync(card.Feature.ProjectId))[taskId];
            var html = await Render<KanbanCard>(new() { ["Task"] = card, ["FleetStatus"] = status });
            if (surface == "board")
            {
                Assert.Contains("is-working", html);
                Assert.Contains("In QA · running tests · " + Bot, html);
                return;
            }
            Assert.DoesNotContain("board-card-queue-btn", html);
            Assert.DoesNotContain("worker-face", html);
        }
        else if (surface == "header")
        {
            var html = await Render<FleetCardSummaryHeader>(new() { ["TaskId"] = taskId });
            Assert.Contains(">QA</strong>", html);
            Assert.Contains("running tests", html);
        }
        else if (surface == "timeline")
        {
            var html = await Render<FleetCardTimeline>(new() { ["TaskId"] = taskId });
            Assert.Contains("QA · running tests", html);
            Assert.DoesNotContain("Being built", html);
        }
        else
        {
            var board = await events.GetBoardAsync(taskId);
            var team = TeamMapState.Next(null, new(card.Feature.ProjectId, clock.Now, true, true,
                null, null, null, new Dictionary<int, TeamTicketInfo>(), [], []));
            RenderFragment ticket = b =>
            {
                b.OpenComponent<TeamTicket>(0);
                b.AddAttribute(1, "Item", card);
                b.CloseComponent();
            };
            RenderFragment detail = b =>
            {
                b.OpenComponent<CascadingValue<FleetCardBoardView>>(0);
                b.AddAttribute(1, "Value", board);
                b.AddAttribute(2, "ChildContent", ticket);
                b.CloseComponent();
            };
            var html = await Render<CascadingValue<TeamMapState>>(new() { ["Value"] = team, ["ChildContent"] = detail });
            Assert.Contains($"QA bot {Bot} is testing this card", html);
            Assert.Contains($"Desk · {Bot}", html);
            Assert.DoesNotContain("No PC observed", html);

            board = board with { Status = "queued", HasActiveLease = false,
                Work = FleetStageState.Resolve("qa", "qa", "queued", null, null, null) };
            card.Dependencies.Add(new() { DependsOnTaskItemId = 42, DependsOnTaskItem = new() { Name = "Pending" } });
            html = await Render<CascadingValue<TeamMapState>>(new() { ["Value"] = team, ["ChildContent"] = detail });
            Assert.Contains("Waiting on #42", html);
            Assert.DoesNotContain("Waiting for a bot", html);
            card.ClaimedBy = "old holder";
            card.ClaimedAt = clock.Now.AddDays(-2).UtcDateTime;
            html = await Render<CascadingValue<TeamMapState>>(new() { ["Value"] = team, ["ChildContent"] = detail });
            Assert.Contains("The board claim expired", html);
        }
    }

    [Theory]
    [InlineData("brief-read", "Brief read")]
    [InlineData("working", "Working")]
    [InlineData("tests", "Tests")]
    public async Task DrawerUsesReportedStepsAndKeepsBuildingSubphase(string phase, string label)
    {
        await store.RecordAsync(taskId, new(Pc, Bot, phase));
        await store.RecordAsync(taskId, new(Pc, Bot, "stalled", "disk full"));
        var status = await store.GetLaneAsync(Pc, Bot);
        var model = new FleetLaneDrawerModel(new(Pc, "Desk", "pc", "online", true, clock.Now,
            [], [], [], [], [], [], [], null), new(Bot, "Codex", null, null, true, null, null), status, clock.Now.UtcDateTime);
        Assert.Equal("Building", model.Current);
        Assert.Equal(label, model.SubPhase);
        Assert.Equal("stalled", model.State);
        Assert.False(model.Reported("Review"));
        Assert.Equal(9, FleetLaneDrawerModel.Steps.Length);
        Assert.Null((model with { Status = status with { PrUrl = "javascript:void(0)" } }).PrUrl);
    }

    [Fact]
    public async Task HttpRoutesValidateHolderAndReturnCurrentClaim()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(store);
        await using var app = builder.Build();
        app.MapFleetPhaseEndpoints();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var route = $"/api/fleet/cards/{taskId}/phase";
        var write = new FleetPhaseWrite(Pc, Bot, "qa", OccurredAt: clock.Now,
            LeaseId: (await store.GetLaneAsync(Pc, Bot)).LeaseId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(route, write with { LeaseId = -1 })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(route, write with { LaneId = "wrong" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(route, write with { Phase = "invalid" })).StatusCode);
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(route, write)).StatusCode);
        var lane = await client.GetFromJsonAsync<FleetLaneStatus>($"/api/fleet/lanes/{Pc}/{Bot}");
        Assert.Equal(taskId, lane!.CurrentTaskId);
        Assert.Equal("qa", Assert.Single(lane.Events).Phase);
        await app.StopAsync();
    }
}
