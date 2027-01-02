using System.Text.Json;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests;

public sealed class FleetMapTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-26T12:00:00Z");
    private static readonly TaskItem Card = new() { Id = 7, Name = "Fix the clock", Status = WorkStatus.InProgress };
    private static readonly FleetLiveAssignment Assignment = new(1, 10, "Workshop", 2, 1, [], true, ["any"], null);
    private static readonly FleetTaskLeaseView Lease = new(1, 7, 10, "pc:Desk", "CX", "Codex", 900,
        Now.UtcDateTime.AddMinutes(-12), Now.UtcDateTime, Now.UtcDateTime.AddMinutes(3));
    private static readonly FleetLiveMachine Pc = new("pc:Desk", "Desk", "pc", "online", true, Now.AddMinutes(-1),
        [new("cx", "idle"), new("CC", "idle")], [], [new("Codex", true, 1, false)], [Assignment], [Lease], [], [], null, "online", Now.AddMinutes(-1));
    private static readonly FleetWorkQueueItemView Item = new(1, 10, 8, 1, "owner", Now.UtcDateTime,
        null, null, null, "queued", null, null, null, null, "Next card", "build", "dev", null);

    private static FleetMapModel Build(FleetLiveMachine machine, FleetWorkQueueItemView? item = null,
        TeamMachine? source = null, bool capped = false)
    {
        var feed = TeamSnapshot.Empty(10) with { Machines = source == null ? [] : [source] };
        return FleetMapModel.Build(new(Now, true, [machine]), feed,
            new(10, true, [item ?? Item], 1, 0, 2, 2, capped), [Card], [], Now);
    }

    [Fact]
    public void RunningVmCountsAsOnlineAndCanAcceptWorkWithoutAWorkerHeartbeat()
    {
        var vm = Pc with { MachineId = "vm:Desk", Kind = "vm", WorkerStatus = null, WorkerHeartbeatAt = null,
            ActiveLeases = [Lease with { MachineId = "vm:Desk" }] };
        var model = Build(vm);
        var room = Assert.Single(model.Rooms);
        Assert.True(room.Online);
        Assert.Equal(1, model.Rooms.Count(r => r.Online));
        Assert.Equal("Last seen 1m ago", room.Heartbeat);
        Assert.Null(model.Reason);
        Assert.Null(Assert.Single(room.Lanes, l => l.Busy).Problem);
        var drawer = new FleetLaneDrawerModel(vm, Assert.Single(room.Lanes, l => !l.Busy), null, Now.UtcDateTime);
        Assert.Equal("ready", drawer.State);
        Assert.Equal("60s ago", drawer.Heartbeat);
        Assert.False(Build(vm with { Assignments = [], ActiveLeases = [], HeartbeatAt = null }).Rooms[0].Inactive);
    }

    [Fact]
    public async Task StoppedVmIsOfflineEvenWithRecentInventory()
    {
        var vm = Pc with { MachineId = "vm:Desk", Kind = "vm", Status = "offline", WorkerStatus = null,
            WorkerHeartbeatAt = null, HeartbeatAt = Now.AddSeconds(-41), ActiveLeases = [] };
        var model = Build(vm);
        var room = Assert.Single(model.Rooms);
        Assert.False(room.Online);
        Assert.Equal(0, model.Idle);
        var drawer = new FleetLaneDrawerModel(vm, room.Lanes[0], null, Now.UtcDateTime);
        Assert.Equal("offline", drawer.State);
        Assert.Equal("unknown", drawer.Heartbeat);
        Assert.Null(room.Heartbeat);

        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<FleetMap>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["Model"] = model }))).ToHtmlString());
        Assert.Contains("0 of 2 lanes busy", html);
        Assert.DoesNotContain("Last seen", html);
    }

    [Fact]
    public void WorkerPresenceOverridesInventoryAndKeepsAssignedOfflineMachinesVisible()
    {
        var offline = Pc with { WorkerStatus = "offline", WorkerHeartbeatAt = Now.AddHours(-3),
            HeartbeatAt = Now, Lanes = [], ActiveLeases = [] };
        var room = Assert.Single(Build(offline).Rooms);
        Assert.Equal("Last seen 3h 0m ago", room.Heartbeat);
        Assert.False(room.Online);
        Assert.False(room.Inactive);
        Assert.True(Build(offline with { Assignments = [] }).Rooms[0].Inactive);
        Assert.True(Build(Pc with { Status = "offline" }).Rooms[0].Online);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepeatedLaneHistoryShowsOneFailureAndPrefersCurrentHolder(bool held)
    {
        var pc = Pc with { Lanes = [new("a", "idle"), new("b", "idle"), new("cx", "idle")],
            ActiveLeases = held ? [Lease] : [] };
        NeedsYouItem item = new(7, 10, "Workshop", "Fix", "QA failed", "stuck", Now.UtcDateTime, "Open", "/");
        var model = FleetMapModel.Build(new(Now, true, [pc]), TeamSnapshot.Empty(10),
            new(10, true, [], 0, 0, 0, 0, false), [Card], [], Now,
            stuck: new Dictionary<int, NeedsYouItem> { [7] = item },
            lastTasks: pc.Lanes.ToDictionary(l => ("PC:DESK", l.Name.ToUpperInvariant()), _ => 7),
            nextByTask: new Dictionary<int, string?> { [7] = item.Reason });
        var lane = Assert.Single(Assert.Single(model.Rooms).Lanes, l => l.StuckCard != null);
        Assert.Equal(held, lane.Busy);
        if (held) Assert.Equal(item.Reason, lane.Next);
    }

    [Fact]
    public async Task StuckCardsFlagCurrentAndPreviousWorkWithoutMakingIdleLanesBusy()
    {
        NeedsYouItem failure = new(3620, 10, "Workshop", "Fix", "Checks failed.", "stuck",
            Now.UtcDateTime, "Open PR", "https://github.com/example/repo/pull/1");
        var model = FleetMapModel.Build(new(Now, true, [Pc]), TeamSnapshot.Empty(10),
            new(10, true, [], 0, 0, 0, 0, false), [Card], [], Now,
            stuck: new Dictionary<int, NeedsYouItem> { [3620] = failure, [7] = failure with { TaskId = 7 } },
            lastTasks: new Dictionary<(string, string), int> { [("PC:DESK", "CC")] = 3620 });
        Assert.Equal(1, model.Idle);
        Assert.Equal(1, model.Working);
        Assert.Equal(7, model.Rooms[0].Lanes[0].StuckCard?.TaskId);
        var idle = model.Rooms[0].Lanes[1];
        Assert.Equal(failure, idle.StuckCard);

        using var factory = new SqliteFileTestFactory();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<KanbanFlow.Data.AppDbContext>>(factory)
            .AddSingleton(new FleetLeaseStore(factory, TimeProvider.System, new(factory)))
            .AddSingleton(new WorkerLeaseService(factory, null!, new(), TimeProvider.System))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var map = (await renderer.RenderComponentAsync<FleetMap>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["Model"] = model }))).ToHtmlString();
            Assert.Contains("/needs-you?kind=stuck", map);
            Assert.Contains("2 cards stuck", map);
            Assert.Contains("Stuck #3620", map);
            Assert.Matches("class=\"project\"[^>]*>Workshop</span>", map);
            var drawer = (await renderer.RenderComponentAsync<FleetLaneDrawer>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["Model"] = new FleetLaneDrawerModel(Pc, idle, null, Now.UtcDateTime) }))).ToHtmlString();
            Assert.Contains("Last card #3620 is stuck", drawer);
            Assert.Matches("class=\"project\"[^>]*>Workshop</span>", drawer);
            Assert.Contains("Checks failed.", drawer);
            Assert.Contains("/project/10?task=3620", drawer);
            Assert.DoesNotContain(">Ready<", drawer);
        });
    }

    [Fact]
    public void LaneOnlyLinkRequiresOneMatchingMachine()
    {
        var model = Build(Pc);
        Assert.Equal(Pc.MachineId, model.UniqueMachineForLane("CX"));
        Assert.Null(model.UniqueMachineForLane("unknown"));
        var room = Assert.Single(model.Rooms);
        var shared = model with { Rooms = [room, room with { Machine = Pc with { MachineId = "pc:Other" } }] };
        Assert.Null(shared.UniqueMachineForLane("cx"));
    }

    [Fact]
    public void DrawerShowsDispatchedQaBeforeFirstPhase()
    {
        var model = Build(Pc, Item with { TaskId = 7, Stage = "qa", Status = "dispatched" });
        var lane = Assert.Single(model.Rooms).Lanes[0];
        var drawer = new FleetLaneDrawerModel(Pc, lane, null, Now.UtcDateTime);
        Assert.Equal("QA", drawer.Current);
        Assert.Equal("dispatched", drawer.SubPhase);
    }

    [Fact]
    public void LeaseJoinsInventoryByLaneAndUsesDispatchedStage()
    {
        var model = Build(Pc, Item with { TaskId = 7, Stage = "qa", Status = "dispatched" });
        var room = Assert.Single(model.Rooms);
        Assert.Equal("Last seen 1m ago", room.Heartbeat);
        Assert.Equal(1, room.Busy);
        Assert.Equal(2, room.Lanes.Count);
        var lane = room.Lanes[0];
        Assert.Equal(7, lane.Card!.Id);
        Assert.Equal(Card.Name, lane.Card.Name);
        Assert.Equal("qa", lane.Card.Stage);
        Assert.Equal("12m", lane.Elapsed);
        Assert.Equal("Idle", room.Lanes[1].State);
        Assert.Empty(model.Waiting);
        Assert.Null(model.Reason);
    }

    [Fact]
    public void StaleWorkerCannotOverrideCurrentLeaseOnMap()
    {
        var machine = Pc with { Lanes = [new("CX", "offline", Source: "worker", Stale: true,
            CardId: 987, LeaseId: 654, Error: "Old failure")] };
        var lane = Assert.Single(Build(machine).Rooms[0].Lanes);
        Assert.Equal(Lease.TaskId, lane.Card?.Id);
        Assert.Equal("Working", lane.State);
        Assert.Null(lane.Problem);

        var released = Assert.Single(Build(machine with { ActiveLeases = [] }).Rooms[0].Lanes);
        Assert.Null(released.Card);
        Assert.False(released.Busy);
    }

    [Theory]
    [InlineData("error", "Error")]
    [InlineData("stalled", "Stalled")]
    public async Task UnclaimedProblemLaneShowsProblemWithoutCountingAsBusy(string state, string label)
    {
        var model = Build(Pc with { ActiveLeases = [],
            Lanes = [new("CX", state, Source: "worker", Error: "claim failed")] });
        var room = Assert.Single(model.Rooms);
        Assert.Equal(0, room.Busy);
        Assert.Equal(label, Assert.Single(room.Lanes).State);
        Assert.Equal("Matching lanes are stopped or stuck.", model.Reason);

        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<FleetMap>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["Model"] = model }))).ToHtmlString());
        Assert.Matches("class=\"slot\"[^>]*>claim failed</span>", html);
        Assert.DoesNotContain("Card not reported", html);
    }

    [Fact]
    public void StalledWorkerWithMatchingLeaseStillCountsAsBusy()
    {
        var room = Assert.Single(Build(Pc with
            { Lanes = [new("CX", "stalled", Source: "worker", LeaseId: Lease.Id)] }).Rooms);
        Assert.Equal(1, room.Busy);
        Assert.Equal("Stalled", Assert.Single(room.Lanes).State);
    }

    [Fact]
    public async Task BothMapsUseWorkerLanesAndAgreeAfterRestartWithACompletedHeartbeatCard()
    {
        using var db = new SqliteTestFactory();
        var clock = new FakeTimeProvider(Now);
        var options = new FleetWorkerOptions();
        var azure = new AzureVmDiscovery(options, NullLogger<AzureVmDiscovery>.Instance);
        var assignments = new FleetAssignmentStore(db);
        var store = new FleetHeartbeatStore(db, clock, options);
        var reporters = Enumerable.Range(1, 9).Select(i => new { name = $"TQ-claude{i}", state = "idle" }).ToArray();
        var json = JsonSerializer.Serialize(new
        {
            generated = Now.AddMinutes(-4),
            pcs = new[] { new { name = "T00FJLE", reachable = true, lanes = reporters } }
        });
        string[] workers = ["gsd-claude-1", "gsd-codex-1"];
        FleetHeartbeatRequest heartbeat = new("T00FJLE", null, null, null, null, null, null, 3620, null, null, null, null);

        async Task CheckMaps(FleetHeartbeatStore beats, string[] expected, string status = "online")
        {
            var now = clock.GetUtcNow();
            var composer = new FleetLiveComposer(beats, azure, clock);
            var live = new FleetLiveService(db, assignments, new FleetLeaseStore(db, clock, assignments), beats, clock);
            var inventory = TeamMapFeed.ParseInventory(json, now);
            Assert.Equal(9, Assert.Single(inventory.Machines).ReporterLanes!.Count);
            async Task<TeamSnapshot> ProjectFeed(int boardId)
            {
                var board = JsonSerializer.Serialize(new { projectId = boardId, schemaVersion = 1 });
                var parsed = TeamMapFeed.Parse(51, board, json, now);
                return TeamMapState.Next(null, await composer.OverlayAsync(parsed, default)).Snapshot;
            }

            foreach (var input in new[] { await ProjectFeed(51), TeamSnapshot.Empty(0), await ProjectFeed(52) })
            {
                var feed = await composer.ForMapAsync(input, _ => Task.FromResult(inventory), default);
                var snapshot = await live.GetAsync(new FleetInventory(feed.At, !feed.VmReadFailed, feed.Machines));
                var model = FleetMapModel.Build(snapshot, feed, new(feed.ProjectId, false, [], 0, 0, 0, 0, false),
                    feed.ProjectId == 51 ? [new TaskItem { Id = 3620, Name = "Done card", Status = WorkStatus.Done }] : [],
                    feed.ProjectId == 0 ? [new FleetMapCard(3620, 51, "Done card", "Done", null, false, Done: true)] : [], now);
                var room = Assert.Single(model.Rooms);
                Assert.Equal("pc:T00FJLE", room.Machine.MachineId);
                Assert.Equal(status, room.Machine.WorkerStatus);
                Assert.Equal(expected, room.Lanes.Select(l => l.Name));
            }
        }

        await store.RecordAsync(heartbeat, default);
        await CheckMaps(store, []);
        await store.RecordAsync(heartbeat with
        {
            Lanes = JsonSerializer.SerializeToElement(workers.Select(laneId => new { laneId, state = "idle" }))
        }, default);
        await CheckMaps(store, workers);
        // Only the machine heartbeat survives a restart, until another lane report arrives.
        var restarted = new FleetHeartbeatStore(db, clock, options);
        await CheckMaps(restarted, []);
        // Once the worker is offline, the still-current inventory supplies all nine lanes again.
        clock.Advance(options.HeartbeatOfflineAfter);
        await CheckMaps(restarted, reporters.Select(r => r.name).ToArray(), "offline");
    }

    [Fact]
    public void OnlyFreshWorkersSuppressIdleReporterLanes()
    {
        FleetLane worker = new("CX", "idle", Source: "worker");
        FleetLane idle = new("old", "idle", HeartbeatAt: Now);
        FleetLane card = new("card", "idle", CardId: 7, HeartbeatAt: Now);
        FleetLane reference = new("ref", "idle", "#8", HeartbeatAt: Now);
        var merged = FleetLiveService.MergeLanes([worker], [idle, card, reference], Now);
        Assert.Equal([worker, card, reference], merged);
        var room = Assert.Single(Build(Pc with { Lanes = merged, ActiveLeases = [] }).Rooms);
        Assert.Equal(7, Assert.Single(room.Lanes, l => l.Busy).Card?.Id);
        Assert.Contains(idle, FleetLiveService.MergeLanes([worker with { Stale = true }], [idle], Now));
        Assert.Contains(idle, FleetLiveService.MergeLanes([], [idle], Now));
        FleetLane working = new("running", "working", HeartbeatAt: Now);
        FleetLane finishing = new("ending", "finishing", HeartbeatAt: Now);
        Assert.Equal([working, finishing, card, reference], FleetLiveService.MergeLanes(
            [], [idle, working, finishing, card, reference], Now, workerOnline: true));
    }

    [Fact]
    public void WorkerWinsByNameAndExpiredReporterSamplesRemainApiOnly()
    {
        var old = TeamMapFeed.ParseInventory("""
            {"generated":"2026-12-26T11:49:00Z","pcs":[{"name":"Desk","reachable":true,
              "lanes":[{"name":"phantom","state":"working"}]}]}
            """, Now);
        var reporter = Assert.Single(Assert.Single(old.Machines).ReporterLanes!);
        var merged = FleetLiveService.MergeLanes(
            [new("cx", "working", Provider: "claude", Source: "worker", CardId: 7, HeartbeatAt: Now)],
            [reporter, new("CX", "working"), new("CC", "finishing", HeartbeatAt: Now.AddMinutes(-9))], Now);
        Assert.Equal(["cx", "phantom", "CC"], merged.Select(l => l.Name));
        Assert.True(merged[1].Stale);
        Assert.Equal("reporter", merged[2].Source);
        var room = Assert.Single(Build(Pc with { Lanes = merged }).Rooms);
        Assert.Equal(["cx", "CC"], room.Lanes.Select(l => l.Name));
        Assert.Equal("claude", room.Lanes[0].Provider);
        Assert.Equal(7, room.Lanes[0].Card!.Id);
    }

    [Fact]
    public void OfflineRoomKeepsWorkButCannotTakeQueuedCards()
    {
        var model = Build(Pc with { WorkerStatus = "offline", WorkerHeartbeatAt = null, HeartbeatAt = Now });
        Assert.Equal("No online PC has a lane for this project.", model.Reason);
        Assert.Equal("Never seen", model.Rooms[0].Heartbeat);
        Assert.Equal("PC offline", model.Rooms[0].Lanes[0].Problem);
        Assert.Equal(7, model.Rooms[0].Lanes[0].Card!.Id);
    }

    [Fact]
    public void HeartbeatWithoutLeaseOrInventoryStillShowsWork()
    {
        var model = Build(Pc with { ActiveLeases = [], Lanes = [] },
            source: new("Desk", true) { CurrentCardId = 7, RateLimited = true });
        var lane = Assert.Single(model.Rooms[0].Lanes);
        Assert.Equal(7, lane.Card!.Id);
        Assert.Equal("Stuck", lane.State);
        Assert.Equal("Provider rate limited", lane.Problem);
    }

    [Fact]
    public void DuplicateReportsUseLatestLeaseAndQuietLeaseShowsWhy()
    {
        var older = Lease with { TaskId = 11, AcquiredAt = Lease.AcquiredAt.AddMinutes(-1), HeartbeatAt = Now.UtcDateTime };
        var model = Build(Pc with { Lanes = [], ActiveLeases = [older, Lease with { HeartbeatAt = Now.UtcDateTime.AddMinutes(-6) }] });
        var lane = Assert.Single(model.Rooms[0].Lanes);
        Assert.Equal(7, lane.Card!.Id);
        Assert.Equal("No recent lease heartbeat", lane.Problem);
    }

    [Fact]
    public void QueueExplainsProjectLimitsAndTargetsOnlyWhenNeeded()
    {
        Assert.Null(Build(Pc).Reason);
        Assert.Contains("No online PC", Build(Pc with { Assignments = [Assignment with { Enabled = false }] }).Reason);
        Assert.Contains("No online PC", Build(Pc with { Assignments = [Assignment with { ProjectId = 2 }] }).Reason);
        Assert.Contains("busy", Build(Pc with { Assignments = [Assignment with { MaxLanes = 1 }] }).Reason);
        Assert.Contains("busy", Build(Pc, Item with { TargetLaneId = "cx" }).Reason);
        Assert.Contains("matches", Build(Pc, Item with { TargetMachineId = "pc:Other" }).Reason);
        Assert.Contains("Review is full", Build(Pc, capped: true).Reason);
        Assert.Null(Build(Pc, Item with { Stage = "review" }, capped: true).Reason);
    }

    [Fact]
    public void SharedLaneNamesStayWithTheirOwnPcAndProjectWorkComesFirst()
    {
        var other = Pc with
        {
            MachineId = "pc:Other", Name = "Other", Assignments = [],
            ActiveLeases = [Lease with { TaskId = 21, MachineId = "pc:Other", ProjectId = 9 }]
        };
        var model = FleetMapModel.Build(new(Now, true, [other, Pc]), TeamSnapshot.Empty(10),
            new(10, true, [Item], 1, 0, 2, 0, false), [Card],
            [new(21, 9, "Other card", "review", null, false)], Now);
        Assert.Equal(2, model.Rooms.Count);
        Assert.Equal("Desk", model.Rooms[0].Machine.Name);
        Assert.Equal(7, model.Rooms[0].Lanes[0].Card!.Id);
        Assert.Equal("Other card", model.Rooms[1].Lanes[0].Card!.Name);
        Assert.Equal(9, model.Rooms[1].Lanes[0].Card!.ProjectId);
        Assert.Null(model.Reason);
    }

    [Fact]
    public void StoppedWorkerAndMissingRequiredProviderExplainWhyWorkWaits()
    {
        var stopped = Build(Pc with { Lanes = [new("CC", "stopped")], ActiveLeases = [] });
        Assert.Equal("Worker stopped", stopped.Rooms[0].Lanes[0].Problem);
        Assert.Contains("stopped", stopped.Reason);
        var missing = Build(Pc with { Capabilities = [new("codex", "Codex", null, null, false)] },
            Item with { TargetEngine = "codex" });
        Assert.Contains("requirements", missing.Reason);
    }

    [Theory]
    [InlineData(10, true, 2, true)]
    [InlineData(11, true, 2, false)]
    [InlineData(10, false, 2, false)]
    [InlineData(10, true, 0, false)]
    public async Task IdleDrawerOffersSendOnlyForAssignedProject(int project, bool enabled, int capacity, bool send)
    {
        using var factory = new SqliteFileTestFactory();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<KanbanFlow.Data.AppDbContext>>(factory)
            .AddSingleton(new FleetLeaseStore(factory, TimeProvider.System, new(factory)))
            .AddSingleton(new WorkerLeaseService(factory, null!, new(), TimeProvider.System))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var machine = Pc with
        {
            Assignments = [Assignment with { Enabled = enabled, MaxLanes = capacity }],
            Lanes = [new("CC", "idle", Provider: "claude", Source: "worker", HeartbeatAt: Now.AddSeconds(-8))]
        };
        var lane = Build(machine).Rooms.Single().Lanes.Single(l => !l.Busy);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<FleetLaneDrawer>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ProjectId"] = project, ["Model"] = new FleetLaneDrawerModel(machine, lane, null, Now.UtcDateTime)
            }))).ToHtmlString());
        Assert.Contains("claude", html);
        Assert.Contains("heartbeat 8s ago", html);
        Assert.Contains("No phase updates yet", html);
        Assert.Equal(send, html.Contains("Send a card here"));
        Assert.Equal(!send, html.Contains("Not assigned here"));
    }

    [Theory]
    [InlineData("online", "idle", null)]
    [InlineData("online", "stopped", "Worker stopped")]
    [InlineData("online", "stuck", "Worker is stuck")]
    [InlineData("offline", "working", "PC offline")]
    public async Task MapRendersRoomQueueFocusAndCardControls(string pcState, string worker, string? problem)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<FleetMap>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Model"] = FleetMapModel.Build(new(Now, true, [Pc with
                    { WorkerStatus = pcState, Lanes = [new("cx", worker), new("CC", "idle")] }]),
                    TeamSnapshot.Empty(10), new(10, true, [Item], 1, 0, 2, 2, false), [Card], [], Now,
                    new Dictionary<int, FleetLaneStatus> { [Lease.Id] = new("pc:Desk", "CX", "Codex", true,
                        7, Card.Name, "working", null, null, null, null, [], 10, Lease.Id, Lease.AcquiredAt,
                        Lease.HeartbeatAt, null, null) }),
                ["Project"] = new Project { Id = 10, Name = "Workshop" },
                ["FocusCardId"] = 7
            }));
            return root.ToHtmlString();
        });
        Assert.Contains("1 queued for this project", html);
        Assert.Contains("Desk", html);
        Assert.Contains("1 of 2 lanes busy", html);
        Assert.Contains("Codex", html);
        Assert.Contains(problem == null ? "Working focused" : "Stuck focused", html);
        if (problem != null) Assert.Contains(problem, html);
        Assert.Contains("Fix the clock", html);
        Assert.Contains("Workshop", html);
        Assert.Contains("Remove card 8 from queue", html);
    }

    [Fact]
    public async Task AllProjectsMapAndDrawerNameTheCardProject()
    {
        var other = Pc with
        {
            MachineId = "pc:Other", Name = "Other",
            ActiveLeases = [Lease with { Id = 2, TaskId = 21, ProjectId = 9, MachineId = "pc:Other" }],
            Lanes = [new("cx", "idle")]
        };
        var model = FleetMapModel.Build(new(Now, true, [Pc, other]), TeamSnapshot.Empty(0),
            new(0, false, [], 0, 0, 0, 0, false), [],
            [new(7, 10, "Fix the clock", "build", null, false, ProjectName: "Workshop"),
             new(21, 9, "Other card", "review", null, false, ProjectName: "KanbanFlow-v2")], Now);
        Assert.Equal("Workshop", Assert.Single(model.Rooms, r => r.Machine.Name == "Desk").Lanes[0].ProjectName);
        Assert.Equal("KanbanFlow-v2", Assert.Single(model.Rooms, r => r.Machine.Name == "Other").Lanes[0].Card!.ProjectName);

        var idle = Assert.Single(Build(Pc with { ActiveLeases = [], Lanes = [new("CC", "idle")] }).Rooms).Lanes[0];
        var last = new FleetLaneStatus("pc:Desk", "CC", "claude", true, null, null, null, null, null, null, null, [],
            null, null, null, null, null, null, 3689, "Fleet e2e smoke test")
        { LastProjectId = 51, LastProjectName = "KanbanFlow-v2" };

        using var factory = new SqliteFileTestFactory();
        var clock = TimeProvider.System;
        var assignments = new FleetAssignmentStore(factory);
        var beats = new FleetHeartbeatStore(factory, clock, new());
        var tasks = new TaskService(factory);
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        try
        {
            var queue = new FleetWorkQueueStore(factory, clock, assignments, beats, new ServiceCollection().BuildServiceProvider());
            var pipeline = new FleetHandoffPipelineService(factory,
                new FleetHandoffStore(factory, new TaskResourceService(factory, new TaskAttachmentStorage(attachments)), tasks),
                queue, new FleetLeaseStore(factory, clock, assignments), tasks, clock, new FleetCardEventStore(factory, clock, tasks));
            await using var services = new ServiceCollection().AddLogging()
                .AddSingleton<IJSRuntime>(new DrawerJs())
                .AddSingleton(new WorkerActionService(factory, clock, queue, pipeline, new FleetPhaseEventStore(factory, clock),
                    beats, assignments, new ClaimTtlSetting(ClaimPolicy.DefaultTtl)))
                .BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var map = (await renderer.RenderComponentAsync<FleetMap>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { ["Model"] = model }))).ToHtmlString();
                Assert.Matches("class=\"project\"[^>]*>Workshop</span>", map);
                Assert.Matches("class=\"project\"[^>]*>KanbanFlow-v2</span>", map);
                Assert.Contains("#7", map);
                Assert.Contains("#21", map);

                var busy = Assert.Single(model.Rooms, r => r.Machine.Name == "Desk").Lanes[0];
                var current = (await renderer.RenderComponentAsync<FleetLaneDrawer>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { ["Model"] = new FleetLaneDrawerModel(Pc, busy, null, Now.UtcDateTime) }))).ToHtmlString();
                Assert.Contains("Current card", current);
                Assert.Matches("class=\"project\"[^>]*>Workshop</span>", current);
                Assert.Contains("#7 · Fix the clock", current);

                var drawer = (await renderer.RenderComponentAsync<FleetLaneDrawer>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { ["Model"] = new FleetLaneDrawerModel(Pc, idle, last, Now.UtcDateTime) }))).ToHtmlString();
                Assert.Contains("Last card", drawer);
                Assert.Matches("class=\"project\"[^>]*>KanbanFlow-v2</span>", drawer);
                Assert.Contains("#3689 · Fleet e2e smoke test", drawer);
            });
        }
        finally { Directory.Delete(attachments, true); }
    }

    private sealed class DrawerJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => throw new NotSupportedException();
    }

    [Fact]
    public void MapUsesAccessibleButtonsResponsiveGridAndMotionPreference()
    {
        var css = RepositorySource.Read("src/KanbanFlow/Components/Shared/FleetMap.razor.css");
        var markup = RepositorySource.Read("src/KanbanFlow/Components/Shared/FleetMap.razor");
        Assert.Contains("prefers-reduced-motion: no-preference", css);
        Assert.Contains("transition:", css);
        Assert.Contains(":focus-visible", css);
        Assert.Contains("grid-template-columns: minmax(0, 1fr)", css);
        Assert.Contains("OnLane.InvokeAsync(key)", markup);
        Assert.Contains("<button type=\"button\" class=\"lane ", markup);
        Assert.Contains("aria-expanded=\"@(Selected == key", markup);
    }
}
