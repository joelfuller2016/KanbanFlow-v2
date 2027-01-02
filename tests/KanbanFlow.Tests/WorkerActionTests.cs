using System.Net;
using System.Net.Http.Json;
using KanbanFlow.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed partial class FleetHandoffPipelineTests
{
    [Theory]
    [InlineData("Ready", "send", "send take")]
    [InlineData("Queued", "top", "top up down reassign remove take")]
    [InlineData("Claimed", "stop", "reassign stop")]
    [InlineData("Building", "stop", "reassign stop")]
    [InlineData("Tests", "stop", "reassign stop")]
    [InlineData("Stalled", "retry", "retry reassign stop log")]
    [InlineData("Error", "retry", "retry reassign stop log")]
    [InlineData("Review", "review", "review")]
    [InlineData("Awaiting deploy", "approve", "approve evidence")]
    [InlineData("Done", null, "reopen")]
    [InlineData("Mine", null, "release")]
    [InlineData("Taken", null, "")]
    public void WorkerRegistry(string state, string? primary, string ids)
    {
        foreach (var pending in new[] { false, true })
        {
            var actions = WorkerActionRegistry.For(state, 1, 3, true, null, "PROD", pending);
            Assert.Equal(ids, string.Join(" ", actions.Select(a => a.Id)));
            Assert.Equal(primary, actions.SingleOrDefault(a => a.Primary)?.Id);
            Assert.All(actions, a => Assert.Equal(a.Id is "top" or "up" or "down" or "remove", a.Undo));
        }
    }

    [Theory]
    [InlineData("Review", "review", "Read-only")]
    [InlineData("Awaiting deploy", "evidence", "Read-only")]
    [InlineData("Stalled", "log", "Read-only")]
    [InlineData("Queued", "remove", "Undo available")]
    [InlineData("Awaiting deploy", "approve", "Can't be undone")]
    public void WorkerConsequence(string state, string id, string expected)
    {
        var action = WorkerActionRegistry.For(state, 1, 3, true, "https://github.com/example/repo/pull/738", "PROD")
            .Single(a => a.Id == id);
        Assert.Equal(expected, action.ConsequenceLabel);
    }

    [Fact]
    public async Task RunnerReplacementPullNeedsReviewDespiteApprovedNonPacketHandoff()
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        await using var db = factory.CreateDbContext();
        const string original = "https://github.com/example/repo/pull/12";
        const string replacement = "https://github.com/example/repo/pull/13";
        var now = DateTime.UtcNow;
        db.Tasks.Single(t => t.Id == id).Status = WorkStatus.Review;
        db.FleetTaskHandoffs.Add(new() { TaskId = id, AgentName = "worker", Summary = "PR",
            Packet = false, PrUrl = original, CreatedAt = now.AddHours(-2) });
        db.FleetCardPipelines.Add(new() { TaskId = id, ProjectId = project, Stage = "review",
            ReviewRecorded = true, ReviewVerdict = "approved", Reviewer = "Joel", UpdatedAt = now.AddHours(-1) });
        await db.SaveChangesWithAuditAsync("owner");
        await using var scope = app.Services.CreateAsyncScope();
        var workers = scope.ServiceProvider.GetRequiredService<WorkerActionService>();
        Assert.Null((await workers.GetAsync(id)).Primary);

        await scope.ServiceProvider.GetRequiredService<FleetCardEventStore>().PostUpdateAsync(id,
            new("dev-1", null, "runner", "Replacement PR opened", PrUrl: replacement));
        Assert.Equal(replacement, await FleetPullLink.GetLinkedPrUrlAsync(db, id, default));
        var controls = await workers.GetAsync(id);
        Assert.Equal(replacement, controls.Work?.Decision?.PrUrl);
        Assert.Equal("Review PR", controls.Primary?.Label);
        Assert.Equal(replacement, controls.Primary?.Link);
        var inbox = new NeedsYouService(factory, TimeProvider.System, app.Configuration);
        Assert.Equal(replacement, Assert.Single((await inbox.GetAsync()).Items).ActionUrl);
    }

    [Fact]
    public void CachedMergedPullIsDistinctFromClosed()
    {
        Assert.Equal("merged", GitHubReadCache.ParsePull("""{"number":738,"state":"closed","merged":true}""").State);
        Assert.Equal("closed", GitHubReadCache.ParsePull("""{"number":738,"state":"closed","merged":false}""").State);
    }

    private sealed class StaticJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("closed", false, "closed without merging")]
    [InlineData(null, false, "No pull request is linked")]
    [InlineData("merged", true, "merged")]
    [InlineData("open", true, "open")]
    public async Task DeployDecisionAcrossSurfaces(string? state, bool allowed, string expected)
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        await using (var db = factory.CreateDbContext())
        {
            db.FleetCardPipelines.Add(new()
            {
                TaskId = id, ProjectId = project, Stage = "deploy", QaPassed = true,
                GitHubPrUrl = state == null ? null : "https://github.com/example/repo/pull/738", GitHubPrState = state
            });
            await db.SaveChangesWithAuditAsync("owner");
        }
        using var client = Client(app);
        var view = await Controls(client, id);
        Assert.True(view.YourTurn);
        Assert.Equal(allowed, view.Actions.Any(a => a.Id == "approve"));
        await using var scope = app.Services.CreateAsyncScope();
        var controls = scope.ServiceProvider.GetRequiredService<WorkerActionService>();
        await using var services = new ServiceCollection().AddLogging().AddSingleton(controls)
            .AddSingleton<IJSRuntime>(new StaticJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        foreach (var surface in new[] { "header", "face", "menu" })
        {
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<WorkerBar>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { ["TaskId"] = id, ["Surface"] = surface }))).ToHtmlString());
            Assert.Contains(expected, html);
            Assert.Equal(allowed, html.Contains("Approve deploy"));
        }
        var inbox = new NeedsYouService(factory, TimeProvider.System, app.Configuration);
        var item = Assert.Single((await inbox.GetAsync()).Items, i => i.TaskId == id);
        Assert.Equal(allowed ? "deploy" : "stuck", item.ReasonKind);
        Assert.Contains(expected, item.Reason);
        if (!allowed)
        {
            var action = await client.PostAsJsonAsync($"/api/fleet/cards/{id}/actions/approve", new WorkerCommand(view.Version, OwnerApproved: true));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, action.StatusCode);
            Assert.Contains(expected, await action.Content.ReadAsStringAsync());
        }
        var response = await client.PostAsJsonAsync($"/api/fleet/cards/{id}/approve-deploy", new { actor = "owner", ownerApproved = true });
        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity, response.StatusCode);
        if (!allowed) Assert.Contains(expected, await response.Content.ReadAsStringAsync());
        await using var check = factory.CreateDbContext();
        Assert.Equal(allowed, check.FleetCardPipelines.Single(p => p.TaskId == id).DeployApproved);
    }

    [Fact]
    public async Task FailedQaQueuedForReviewHasOneBotTurn()
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await SeedMachineAsync(factory, project);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, project, id, "review");
        await using (var db = factory.CreateDbContext())
        {
            db.FleetCardPipelines.Single(p => p.TaskId == id).QaPassed = false;
            await db.SaveChangesWithAuditAsync("owner");
        }
        await using var scope = app.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var controls = await provider.GetRequiredService<WorkerActionService>().GetAsync(id);
        var detail = await provider.GetRequiredService<FleetCardEventStore>().GetBoardAsync(id);
        var board = (await ActivatorUtilities.CreateInstance<FleetCardStatusService>(provider).ListAsync(project))[id];
        var decision = Assert.IsType<FleetDecision>(detail.Work?.Decision);
        Assert.Equal(FleetActor.Bot, decision.Actor);
        Assert.Equal("QA failed on TEST.", decision.StuckReason);
        Assert.Equal(decision, controls.Work?.Decision);
        Assert.Equal(decision, board.Work?.Decision);
        Assert.Contains(decision.StuckReason!, detail.Work!.Next);
        Assert.False(controls.YourTurn);
        Assert.False(WorkerActionRegistry.ShowOnBoard(decision));
        var journey = FleetCardJourney.ForCard(WorkStatus.Review, board, null, true);
        Assert.Equal("stuck", journey.Status);
        Assert.Contains(decision.StuckReason!, journey.Text);
        var inbox = new NeedsYouService(factory, TimeProvider.System, app.Configuration);
        var map = await new FleetStuckCache(TimeProvider.System).GetAsync(inbox, default);
        Assert.DoesNotContain(id, map.Keys);
        Assert.DoesNotContain((await inbox.GetAsync()).Items, i => i.TaskId == id);
        Assert.Equal(detail.Work.Next, controls.Work!.Next);
        Assert.Contains(detail.Work.Next, board.Work!.ChipText(journey));
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(provider.GetRequiredService<WorkerActionService>())
            .AddSingleton<IJSRuntime>(new StaticJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        foreach (var surface in new[] { "header", "drawer" })
        {
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<WorkerBar>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { ["TaskId"] = id, ["Surface"] = surface }))).ToHtmlString());
            Assert.Contains(detail.Work.Next, html);
            Assert.DoesNotContain("Your turn", html);
        }
        var queue = await provider.GetRequiredService<FleetWorkQueueStore>().GetAsync(project);
        await using var check = factory.CreateDbContext();
        var model = FleetBoardComposer.Build(new(check.Projects.Single(p => p.Id == project),
            [check.Tasks.Single(t => t.Id == id)], [], [], [], new Dictionary<int, IReadOnlyList<FleetBoardLink>>(),
            [], null, DateTime.UtcNow, Dispatches: queue.Items)
        {
            Decisions = new Dictionary<int, FleetDecision> { [id] = decision }
        });
        Assert.Equal(0, model.NeedsYouCount);
        Assert.Equal(detail.Work.Next, Assert.Single(model.Columns.SelectMany(c => c.Tiles)).StatusLine);

        var pipeline = check.FleetCardPipelines.Single(p => p.TaskId == id);
        pipeline.Stage = "qa";
        check.FleetCardEvents.Add(new() { TaskId = id, Kind = FleetCardEventKinds.Status, Actor = "worker",
            Message = "A human must QA this card.", CreatedAt = DateTime.UtcNow });
        await check.SaveChangesWithAuditAsync("owner");
        var human = await provider.GetRequiredService<WorkerActionService>().GetAsync(id);
        Assert.True(human.YourTurn);
        Assert.Equal(FleetActor.Owner, human.Work!.Decision!.Actor);
        Assert.Equal(human.Work.Next, Assert.Single((await inbox.GetAsync()).Items, i => i.TaskId == id).Reason);
        Assert.Contains("human must QA", human.Work.Next);
        check.FleetCardEvents.Add(new() { TaskId = id, Kind = FleetCardEventKinds.Qa, Actor = "worker",
            Message = "QA failed on TEST.", CreatedAt = DateTime.UtcNow.AddSeconds(1) });
        await check.SaveChangesWithAuditAsync("owner");
        Assert.Equal(FleetActor.Bot, (await FleetDecision.ReadAsync(check, null, default))[id].Actor);
        Assert.DoesNotContain((await inbox.GetAsync()).Items, i => i.TaskId == id);
    }

    [Fact]
    public void WorkerLaneMatchesQueueRoleDefaultsAndCasing()
    {
        var legacy = new WorkerLane("pc:Dell", "legacy", false, null);
        Assert.Null(legacy.DisabledReason("dev"));
        Assert.NotNull(legacy.DisabledReason("qa"));
        Assert.Null((legacy with { Role = "QA" }).DisabledReason("qa"));
    }

    [Fact]
    public async Task WorkerBlockedDuringDispatchHasOneDisabledPrimary()
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        await using (var db = factory.CreateDbContext())
        {
            db.Tasks.Single(t => t.Id == id).WorkerBlocked = true;
            db.FleetWorkQueueItems.Add(new FleetWorkQueueItem
            {
                ProjectId = project, TaskId = id, Status = "dispatched", QueuedBy = "owner"
            });
            await db.SaveChangesWithAuditAsync("owner");
        }
        using var client = Client(app);
        var view = await Controls(client, id);
        Assert.Equal("Error", view.State);
        Assert.Equal("retry", view.Primary?.Id);
        Assert.All(view.Actions.Where(a => a.Id is "retry" or "stop" or "reassign"),
            a => Assert.NotNull(a.DisabledReason));
    }

    private static async Task<WorkerControls> Controls(HttpClient client, int id) =>
        (await client.GetFromJsonAsync<WorkerControls>($"/api/fleet/cards/{id}/actions"))!;

    private static async Task<WorkerResult> Act(HttpClient client, int id, string action, int? undo = null)
    {
        var view = await Controls(client, id);
        var activity = $"/api/fleet/cards/{id}/activity";
        var before = (await client.GetFromJsonAsync<FleetCardBoardView>(activity))!.Events.Count;
        var endpoint = action == "undo" ? $"/api/fleet/cards/{id}/actions/undo" : view.Actions.Single(a => a.Id == action).Api;
        var response = await client.PostAsJsonAsync(endpoint,
            new WorkerCommand(view.Version, "pc:Dell", "other", undo, action == "approve"));
        Assert.True(response.IsSuccessStatusCode, $"{action}: {await response.Content.ReadAsStringAsync()}");
        var events = (await client.GetFromJsonAsync<FleetCardBoardView>(activity))!.Events;
        Assert.Equal(before + 1, events.Count);
        Assert.Contains(events, e => e.Actor == "owner");
        return (await response.Content.ReadFromJsonAsync<WorkerResult>())!;
    }

    private sealed class ActionClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task DispatchSkipsCandidateRemovedAfterSelection()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, id) = await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await Act(client, id, "send");
        await using var dispatch = factory.CreateDbContext();
        var candidate = dispatch.FleetWorkQueueItems.Single(i => i.TaskId == id && i.Status == "queued");
        await Act(client, id, "remove");

        Assert.False(await FleetWorkQueueStore.TryDispatchAsync(dispatch, candidate, "pc:Dell",
            "De-codex-1", WorkStatus.Todo, TimeProvider.System, CancellationToken.None));
        await using var db = factory.CreateDbContext();
        Assert.Equal("removed", db.FleetWorkQueueItems.Single(i => i.Id == candidate.Id).Status);
    }

    [Fact]
    public async Task WorkerReleasesIncompleteBuildWithoutQueueing()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, id) = await SeedAsync(factory);
        await using (var db = factory.CreateDbContext())
        {
            db.FleetCardBriefs.Single(b => b.TaskId == id).TestPlan = "  ";
            await db.SaveChangesWithAuditAsync("owner");
        }
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        Assert.NotNull((await Controls(client, id)).Primary!.DisabledReason);
        await Act(client, id, "take");
        Assert.Equal("Mine", (await Controls(client, id)).State);
        await Act(client, id, "release");
        await using var check = factory.CreateDbContext();
        Assert.Null(check.Tasks.Single(t => t.Id == id).ClaimedBy);
        Assert.Empty(check.FleetWorkQueueItems.Where(i => i.TaskId == id));
    }

    [Fact]
    public async Task WorkerApprovesWhileDeployerHoldsLease()
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await SeedMachineAsync(factory, project);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, project, id, "deploy");
        var taken = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "deployer"
        });
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var view = await Controls(client, id);
        Assert.Equal("Awaiting deploy", view.State);
        Assert.Equal("approve", view.Primary?.Id);
        Assert.Contains(view.Actions, a => a.Id == "stop" && !a.Primary && a.DisabledReason == null);
        await Act(client, id, "approve");
        await using var db = factory.CreateDbContext();
        Assert.True(db.FleetCardPipelines.Single(p => p.TaskId == id).DeployApproved);
        Assert.Equal("De-codex-1", db.FleetTaskLeases.Single(l => l.TaskId == id).LaneId);
    }

    [Fact]
    public async Task MissingLaneOffersExplicitUnpinWithoutChangingQueueOrderOrOtherTargets()
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        await using var scope = app.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkerActionService>();
        await using var db = factory.CreateDbContext();
        db.FleetWorkQueueItems.Add(new() { ProjectId = project, TaskId = id, QueuedBy = "owner",
            Status = "queued", TargetMachineId = "pc:Desk", TargetEngine = "codex", TargetLaneId = "gone", Position = 7 });
        await db.SaveChangesWithAuditAsync("owner");
        var controls = await service.GetAsync(id);
        Assert.True(controls.YourTurn);
        Assert.Contains(controls.Actions, a => a.Id == "unpin");
        Assert.Contains(controls.Actions, a => a.Id == "reassign");
        var detail = await scope.ServiceProvider.GetRequiredService<FleetCardEventStore>().GetBoardAsync(id);
        Assert.Equal(controls.Work!.Next, detail.Work!.Next);
        Assert.Contains("Pinned to lane gone", detail.Work.Next);
        Assert.False((await service.ExecuteAsync(id, "unpin", new(controls.Version))).Stale);
        db.ChangeTracker.Clear();
        var row = db.FleetWorkQueueItems.Single(i => i.TaskId == id);
        Assert.Null(row.TargetLaneId);
        Assert.Equal(("queued", 7, "pc:Desk", "codex"), (row.Status, row.Position, row.TargetMachineId, row.TargetEngine));
        Assert.DoesNotContain((await service.GetAsync(id)).Actions, a => a.Id == "unpin");
    }

    [Fact]
    public async Task WorkerMovesClaimsAndUndo()
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        var tasks = new TaskService(factory);
        var done = await tasks.ToggleDoneAsync(id, "owner");
        var second = await tasks.CreateAsync(new(done.FeatureId, "Second"), "owner");
        var clock = new ActionClock();
        await using var app = await StartAsync(factory, clock: clock);
        using var client = Client(app);
        await Act(client, id, "reopen");
        await Act(client, id, "send");
        await Act(client, id, "take");
        Assert.Equal("Mine", (await Controls(client, id)).State);
        await Act(client, id, "release");
        (await client.PutAsJsonAsync($"/api/fleet/cards/{second.Id}/brief", BriefBody())).EnsureSuccessStatusCode();
        await Act(client, second.Id, "send");
        async Task<int[]> Order() => (await client.GetFromJsonAsync<FleetWorkQueueView>($"/api/projects/{project}/fleet-queue"))!
            .Items.Select(i => i.TaskId).ToArray();
        foreach (var action in new[] { "up", "top", "down", "remove" })
        {
            var target = action == "down" ? id : second.Id;
            var result = await Act(client, target, action);
            Assert.NotNull(result.UndoEventId);
            Assert.Equal(action == "remove" ? new[] { id } : [second.Id, id], await Order());
            await Act(client, target, "undo", result.UndoEventId);
            Assert.Equal([id, second.Id], await Order());
        }
        var removed = await Act(client, id, "remove");
        clock.Now = clock.Now.AddSeconds(8);
        var expired = await client.PostAsJsonAsync($"/api/fleet/cards/{id}/actions/undo",
            new WorkerCommand((await Controls(client, id)).Version, UndoEventId: removed.UndoEventId));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, expired.StatusCode);
        Assert.Equal([second.Id], await Order());
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("retry")]
    [InlineData("reassign")]
    public async Task WorkerInterruptRetainsQaStage(string action)
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await SeedMachineAsync(factory, project);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, project, id, "qa");
        (await client.PostAsJsonAsync("/api/fleet/next", new { machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "qa" })).EnsureSuccessStatusCode();
        var old = await Controls(client, id);
        (await client.PostAsJsonAsync($"/api/fleet/cards/{id}/phase",
            new FleetPhaseWrite("pc:Dell", "De-codex-1", "stalled", "No progress"))).EnsureSuccessStatusCode();
        var stale = await client.PostAsJsonAsync($"/api/fleet/cards/{id}/actions/stop", new WorkerCommand(old.Version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal($"Card #{id} moved to Stalled. Refreshed.", (await stale.Content.ReadFromJsonAsync<WorkerResult>())!.Message);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/tasks/{id}/lease")).StatusCode);
        if (action == "reassign")
        {
            (await client.PostAsJsonAsync("/api/fleet/heartbeat", new { machineId = "pc:Dell", workerVersion = "2", lanesSchema = 1,
                lanes = new[] {
                    new { laneId = "other", state = "idle", provider = "codex", role = "qa" },
                    new { laneId = "dev-only", state = "idle", provider = "codex", role = "dev" }
                } })).EnsureSuccessStatusCode();
            var lanes = await client.GetFromJsonAsync<WorkerLane[]>($"/api/projects/{project}/worker-lanes");
            Assert.Contains(new WorkerLane("pc:Dell", "other", false, "qa"), lanes!);
            Assert.Contains(new WorkerLane("pc:Dell", "dev-only", false, "dev"), lanes!);
            var leaseUrl = $"/api/tasks/{id}/lease";
            var lease = await client.GetFromJsonAsync<FleetTaskLeaseView>(leaseUrl);
            var current = await Controls(client, id);
            var rejected = await client.PostAsJsonAsync($"/api/fleet/cards/{id}/actions/reassign",
                new WorkerCommand(current.Version, "pc:Dell", "dev-only"));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.Contains("requires the qa role", await rejected.Content.ReadAsStringAsync());
            Assert.Equal(lease!.Id, (await client.GetFromJsonAsync<FleetTaskLeaseView>(leaseUrl))!.Id);
            Assert.Equal(current.Version, (await Controls(client, id)).Version);
        }
        if (action == "retry") await Act(client, id, "log");
        Assert.Null((await Act(client, id, action)).UndoEventId);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/tasks/{id}/lease")).StatusCode);
        var renew = await client.PostAsJsonAsync($"/api/tasks/{id}/lease/heartbeat",
            new { machineId = "pc:Dell", laneId = "De-codex-1" });
        if (action == "retry") Assert.Equal(HttpStatusCode.UnprocessableEntity, renew.StatusCode);
        else await AssertRevokedAsync(renew);
        var item = Assert.Single((await client.GetFromJsonAsync<FleetWorkQueueView>($"/api/projects/{project}/fleet-queue"))!.Items);
        Assert.Equal(("queued", "qa", "qa"), (item.Status, item.Stage, item.Role));
        if (action == "reassign") Assert.Equal(("pc:Dell", "other"), (item.TargetMachineId, item.TargetLaneId));
    }

    [Theory]
    [InlineData("review")]
    [InlineData("deploy")]
    public async Task QueuedReviewBelongsToBotAndDeployToOwner(string stage)
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await SeedMachineAsync(factory, project);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, project, id, stage);
        var view = await Controls(client, id);
        Assert.NotNull(view.PrUrl);
        if (stage == "review")
        {
            Assert.False(view.YourTurn);
            Assert.Equal("Queued", view.State);
            return;
        }
        Assert.True(view.YourTurn);
        await Act(client, id, "evidence");
        var rejected = await client.PostAsJsonAsync($"/api/fleet/cards/{id}/actions/approve", new WorkerCommand(view.Version));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        await Act(client, id, view.Primary!.Id);
    }

    private static async Task AssertRevokedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Equal("LEASE_REVOKED", body!["code"]);
        Assert.Equal("owner", body["revokedBy"]);
        Assert.Equal("stopped by owner", body["reason"]);
    }

    [Fact]
    public async Task OwnerStopBlocksReclaimUntilFreshDispatchAndSurvivesCleanup()
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await SeedMachineAsync(factory, project);
        var clock = new ActionClock();
        await using var app = await StartAsync(factory, clock: clock);
        using var client = Client(app);
        await QueueAndTakeAsync(client, project, id);
        var url = $"/api/tasks/{id}/lease";
        var first = (await client.GetFromJsonAsync<FleetTaskLeaseView>(url))!;
        await Act(client, id, "stop");
        await using (var db = factory.CreateDbContext())
        {
            var history = Assert.Single(db.FleetTaskLeaseHistories.Where(h => h.TaskId == id));
            Assert.Equal(first.Id, history.LeaseId);
            Assert.Equal("stopped by owner", history.EndReason);
        }

        var holder = new { machineId = "pc:Dell", laneId = "De-codex-1" };
        var beat = url + "/heartbeat";
        var cleanup = url + "?machineId=pc:Dell&laneId=De-codex-1&reason=failed";
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(cleanup)).StatusCode);
        await AssertRevokedAsync(await client.PostAsJsonAsync(beat, new { machineId = "PC:DELL", laneId = "de-CODEX-1" }));
        var actor = new { actor = "pc:Dell/De-codex-1" };
        await AssertRevokedAsync(await client.PostAsJsonAsync(beat, actor));
        await AssertRevokedAsync(await client.PostAsJsonAsync($"/api/tasks/{id}/claim", actor));
        await AssertRevokedAsync(await client.PostAsJsonAsync(url, holder));
        foreach (var mode in new[] { "assign", "claim" })
            await AssertRevokedAsync(await client.PostAsJsonAsync("/api/fleet/assign",
                new { taskId = id, holder.machineId, holder.laneId, mode, engine = "codex", fromQueue = true }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await client.PostAsJsonAsync(beat, new { holder.machineId, laneId = "other" })).StatusCode);
        Assert.Equal("Queued", (await Controls(client, id)).State);

        (await client.PostAsJsonAsync("/api/fleet/next", holder)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(cleanup + $"&leaseId={first.Id}")).StatusCode);
        var renewed = await client.PostAsJsonAsync(beat, holder);
        renewed.EnsureSuccessStatusCode();
        var lease = (await renewed.Content.ReadFromJsonAsync<FleetLeaseHeartbeatResult>())!.Lease!;
        Assert.NotEqual(first.Id, lease.Id);
        clock.Now = clock.Now.AddSeconds(lease.TtlSeconds + 1);
        var expired = await client.PostAsJsonAsync(beat, holder);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, expired.StatusCode);
        Assert.Contains("no active lease to renew", await expired.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WorkerStopRejectsAReplacementClaimEvenInTheSameState()
    {
        using var factory = new SqliteFileTestFactory();
        var (project, id) = await SeedAsync(factory);
        await SeedMachineAsync(factory, project);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, project, id);
        var first = await Controls(client, id);
        Assert.Equal("Claimed", first.State);
        await Act(client, id, "stop");
        Assert.Equal("Queued", (await Controls(client, id)).State);
        await QueueAndTakeAsync(client, project, id);
        var second = await Controls(client, id);
        Assert.Equal(first.State, second.State);
        Assert.NotEqual(first.Version, second.Version);
        var conflict = await client.PostAsJsonAsync(first.Primary!.Api, new WorkerCommand(first.Version));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(second.Version, (await Controls(client, id)).Version);
        var activity = await client.GetFromJsonAsync<FleetCardBoardView>($"/api/fleet/cards/{id}/activity");
        Assert.Single(activity!.Events, e => e.Kind == "owner-stop");
        Assert.True(activity.HasActiveLease);
    }

    [Fact]
    public void WorkerMarkupAndPhone()
    {
        string Shared(string name) => RepositorySource.Read($"src/KanbanFlow/Components/Shared/{name}.razor");
        Assert.Contains("Surface=\"header\"", Shared("TaskDetailPanel"));
        Assert.DoesNotContain("AssignAndStartWorkAsync", Shared("TaskDetailPanel"));
        Assert.DoesNotContain("ApproveDeployAsync", Shared("FleetCardBriefPanel"));
        Assert.Contains("Surface=\"drawer\"", Shared("FleetLaneDrawer"));
        Assert.Contains("Surface=\"menu\"", RepositorySource.Read("src/KanbanFlow/Components/Pages/ProjectView.razor"));
        Assert.Contains("safe.FocusAsync", Shared("WorkerBar"));
        Assert.Contains("of 9", Shared("KanbanCard"));
        Assert.Contains("worker-journey", Shared("WorkerBar"));
        var css = RepositorySource.Read("src/KanbanFlow/wwwroot/app.css");
        Assert.Contains(".worker-sheet", css);
        Assert.Contains(".worker-header", css);
        Assert.Contains("min-height: 44px", css);
    }
}
