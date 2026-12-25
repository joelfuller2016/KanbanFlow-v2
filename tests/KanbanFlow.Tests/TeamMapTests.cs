using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Html.Parser;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

// Synthetic data in the wire format of Fleet's /api/gsd and /fleet.json.
// Nothing in this suite requires a local listener, account or actual worker.
public sealed class TeamMapTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Inventory = """
        {"generated":"2026-01-01T11:59:59.0000000+00:00","intervalSec":45,
         "pcs":[{"name":"Birch","reachable":true,"address":"PRIVATE-PC"},
                {"name":"Cedar","reachable":false,"error":"PRIVATE-PROBE"}]}
        """;

    private static JsonNode Feed() => JsonNode.Parse("""
        {"projectId":51,"schemaVersion":1,"now":1767268800000,
         "boardOk":true,"boardAt":1767268798000,"total":2,
         "gsd":{"id":"aaaaaaaa-bbb","status":"fresh","runStatus":"running","at":1767268796000},
         "cards":[
           {"id":301,"name":"GSD-31 Sample","owner":"Worker","status":"InProgress","claim":"active",
            "observation":{"gsdTaskId":"T1","worker":{"pc":"Birch","station":"Birch","attemptId":7,
                "pairing":"0123456789abcdef","modelId":"codex","stage":"implement",
                "state":"running","at":1767268785000}}},
           {"id":302,"name":"GSD-32 Other","owner":"Cedar","claimedBy":"Cedar","status":"Todo",
            "claim":"active","observation":{"gsdTaskId":"T2"}}],
         "boardEventsOk":true,
         "boardEvents":[{"id":"board:1","kind":"board","stage":"Claimed","taskId":302,
                         "at":1767268797000,"text":"PRIVATE-NOTE"}],
         "telemetry":{"status":"running","attempt":7,"coordinator":"Cedar","heartbeat":1767268793000,
          "truncated":false,"members":[
             {"taskId":301,"worker":"codex","reviewer":"opus","pc":"Birch"},
             {"taskId":302,"worker":"sonnet","reviewer":"opus","pc":null}],
          "events":[
             {"id":"000000000000000000000001","kind":"seat","stage":"implement","state":"running",
              "at":1767268785000,"taskId":301,"modelId":"codex","pc":"Birch"},
             {"id":"000000000000000000000002","kind":"message","stage":"message","state":"sent",
              "at":1767268790000,"taskId":301,"pc":"Birch","from":"Birch","to":"Cedar","body":"PRIVATE-MSG"},
             {"id":"000000000000000000000003","kind":"check","stage":"candidate","state":"passed",
              "at":1767268794000,"taskId":301,"pc":"Birch","ref":"abcdef123456","checkId":"3333333333333333",
              "exitCode":0,"command":"PRIVATE-COMMAND"}]}}
        """)!;

    private static TeamSnapshot Parse(JsonNode? source = null, string? inventory = Inventory) =>
        TeamMapFeed.Parse(51, (source ?? Feed()).ToJsonString(), inventory, Now);

    [Fact]
    public void AClaimOrModelPlanDoesNotEstablishAMachine()
    {
        var data = Parse();
        Assert.True(data.BoardOk);
        Assert.True(data.RunOk);
        Assert.Equal(7, data.Attempt);
        Assert.Equal("T1", data.Tickets[301].GsdTask);
        Assert.Equal("Birch", data.Tickets[301].Pc);
        Assert.True(data.Tickets[301].Recent);
        Assert.True(Assert.Single(data.Machines, m => m.Name == "Birch").Reachable);
        Assert.False(Assert.Single(data.Machines, m => m.Name == "Cedar").Reachable);
        Assert.Equal("sonnet", data.Tickets[302].Worker);
        Assert.Equal("opus", data.Tickets[302].Reviewer);
        Assert.Null(data.Tickets[302].Pc);
        Assert.False(data.Tickets[302].Recent);
    }

    [Fact]
    public void UseFleetBindingInsteadOfMatchingTheWorkersDisplayName()
    {
        var feed = Feed();
        var worker = feed["cards"]![0]!["observation"]!["worker"]!;
        worker["station"] = "cedar";
        var current = Parse(feed);
        Assert.Equal("Cedar", current.Tickets[301].Pc);
        Assert.True(current.Tickets[301].Recent);
        Assert.Equal("Cedar", Assert.Single(current.Events, e => e.Kind == "seat").Pc);
        Assert.DoesNotContain("0123456789abcdef", JsonSerializer.Serialize(current));
    }

    [Theory]
    [InlineData("pairing")]
    [InlineData("attempt")]
    [InlineData("unlinked")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    public void UnconfirmedStationCannotReceiveAPhysicalMachineTurn(string reason)
    {
        var feed = Feed();
        var worker = feed["cards"]![0]!["observation"]!["worker"]!;
        if (reason == "pairing") worker["pairing"] = null;
        if (reason == "attempt") worker["attemptId"] = 6;
        if (reason == "unlinked") worker["station"] = null;
        if (reason == "missing") worker["station"] = "Other";
        var current = Parse(feed, reason == "duplicate" ? Inventory.Replace("Cedar", "Birch") : Inventory);
        Assert.Null(current.Tickets[301].Pc);
        Assert.Equal(reason is not ("pairing" or "attempt"), current.Tickets[301].Recent);
        var previous = current with { At = Now.AddSeconds(-5), Events = [] };
        var pulse = TeamMapState.Next(previous, current);
        Assert.Contains(301, pulse.Flashes);
        Assert.Empty(pulse.MachineFlashes);
    }

    [Fact]
    public void InterruptedAttemptRetainsBoundHistoryWithoutReportingActivity()
    {
        var feed = Feed();
        feed["gsd"]!["runStatus"] = "blocked";
        feed["telemetry"]!["status"] = "interrupted";
        feed["cards"]![0]!["observation"]!["worker"]!["state"] = "stopped";
        var current = Parse(feed);
        Assert.Equal("blocked", current.RunStatus);
        Assert.Equal("stopped", current.Tickets[301].State);
        Assert.Equal("Birch", current.Tickets[301].Pc);
        Assert.False(current.Tickets[301].Recent);
        var previous = current with { At = Now.AddSeconds(-5), Events = [] };
        Assert.Empty(TeamMapState.Next(previous, current).MachineFlashes);
        feed["gsd"]!["runStatus"] = "running";
        Assert.Empty(Parse(feed).Tickets);
    }

    [Fact]
    public void RecentTurnIsIndependentOfInventoryAndExpiresAtThirtySeconds()
    {
        var feed = Feed();
        var vmOnly = Inventory.Replace("\"pcs\"", "\"vms\"");
        Assert.Null(Parse(feed, vmOnly).Tickets[301].Pc);
        Assert.Null(Parse(feed, Inventory.Replace("11:59:59", "10:59:59")).Tickets[301].Pc);
        var worker = feed["cards"]![0]!["observation"]!["worker"]!;
        worker["at"] = Now.AddSeconds(-30).ToUnixTimeMilliseconds();
        Assert.False(Parse(feed).Tickets[301].Recent);
        worker["at"] = Now.AddMilliseconds(-29999).ToUnixTimeMilliseconds();
        Assert.True(Parse(feed).Tickets[301].Recent);
        worker["at"] = Now.AddMilliseconds(1).ToUnixTimeMilliseconds();
        Assert.Null(Parse(feed).Tickets[301].Pc);
    }

    [Fact]
    public void RetainsMessageEndpointsAndExecutionReceiptsButNoFreeText()
    {
        var feed = Feed();
        feed["cards"]![0]!["observation"]!["worker"]!["state"] = "PRIVATE-ACTIVITY";
        feed["telemetry"]!["events"]![0]!["stage"] = "PRIVATE-INSTRUCTION";
        var data = Parse(feed);
        Assert.False(data.Tickets[301].Recent);
        Assert.Equal("board:1", data.Events[0].Id);
        var msg = Assert.Single(data.Events, e => e.Kind == "message");
        Assert.Equal("Birch", msg.From);
        Assert.Equal("Cedar", msg.To);
        var check = Assert.Single(data.Events, e => e.Kind == "check");
        Assert.Equal("abcdef123456", check.Revision);
        Assert.Equal("3333333333333333", check.Receipt);
        Assert.Equal(0, check.ExitCode);
        Assert.DoesNotContain("PRIVATE-", JsonSerializer.Serialize(data));
    }

    [Theory]
    [InlineData("ref")]
    [InlineData("checkId")]
    [InlineData("exitCode")]
    public void AReportedPassMustHaveConsistentExecutionEvidence(string field)
    {
        var feed = Feed();
        var check = feed["telemetry"]!["events"]![2]!;
        if (field == "exitCode") check[field] = 1;
        else check[field] = null;
        var data = Parse(feed);
        Assert.DoesNotContain(data.Events, e => e.Kind == "check");
        Assert.Contains(data.Events, e => e.Kind == "message");
    }

    [Fact]
    public void DuplicateMachineNamesOrInvalidCardIdentitiesCannotCreateFalseSignals()
    {
        var inventory = Inventory.Replace("Cedar", "Birch");
        Assert.Null(Assert.Single(Parse(inventory: inventory).Machines).Reachable);
        var feed = Feed();
        feed["cards"]![1]!["id"] = 301;
        var duplicate = Parse(feed);
        Assert.False(duplicate.BoardOk);
        Assert.Empty(duplicate.Tickets);
        Assert.Empty(duplicate.Events);
    }

    [Fact]
    public void HandoffsMustReachTheNamedCardAndRemainSeparateFromDirectMessages()
    {
        var feed = Feed();
        var entry = feed["boardEvents"]![0]!;
        entry["stage"] = "Handoff";
        entry["from"] = "GSD-31";
        entry["to"] = "GSD-32";
        var route = Assert.Single(Parse(feed).Events, e => e.Stage == "Handoff");
        Assert.Equal("board", route.Kind);
        Assert.Equal(302, route.TaskId);
        Assert.Null(route.Pc);
        entry["taskId"] = 301;
        Assert.DoesNotContain(Parse(feed).Events, e => e.Stage == "Handoff");
        entry["taskId"] = 302;
        entry["from"] = "GSD-99";
        Assert.DoesNotContain(Parse(feed).Events, e => e.Stage == "Handoff");
    }

    [Fact]
    public void SourceAndTaskBoundariesApplyToEveryEvent()
    {
        var feed = Feed();
        var other = TeamMapFeed.Parse(11, feed.ToJsonString(), Inventory, Now);
        Assert.Empty(other.Tickets);
        Assert.Empty(other.Machines);
        Assert.Empty(other.Events);
        feed["telemetry"]!["events"]![0]!["taskId"] = 900;
        feed["boardEvents"]![0]!["taskId"] = 901;
        var scoped = Parse(feed);
        Assert.DoesNotContain(scoped.Events, e => e.TaskId is 900 or 901);
        Assert.Contains(scoped.Events, e => e.TaskId == 301 && e.Kind == "message");
        feed["projectId"] = 11;
        Assert.Empty(Parse(feed).Events);
        Assert.Empty(Parse(feed).Tickets);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("heartbeat")]
    [InlineData("observation")]
    [InlineData("stale")]
    [InlineData("missing-board")]
    public void WithoutCurrentExecutionEvidenceTheWorkerLightGoesOut(string reason)
    {
        var feed = Feed();
        switch (reason)
        {
            case "draft":
                feed["gsd"]!["runStatus"] = "draft";
                feed["telemetry"]!["status"] = "draft";
                feed["telemetry"]!["attempt"] = null;
                break;
            case "heartbeat":
                feed["telemetry"]!["heartbeat"] = Now.AddMinutes(-4).ToUnixTimeMilliseconds();
                break;
            case "observation":
                feed["cards"]![0]!["observation"]!["worker"]!["at"] = Now.AddSeconds(-31).ToUnixTimeMilliseconds();
                break;
            case "stale":
                feed["gsd"]!["at"] = Now.AddMinutes(-2).ToUnixTimeMilliseconds();
                break;
            case "missing-board":
                feed["boardOk"] = false;
                break;
        }
        var data = Parse(feed);
        Assert.DoesNotContain(data.Tickets.Values, t => t.Recent);
        if (reason == "draft")
        {
            Assert.DoesNotContain(data.Tickets.Values, t => t.Pc != null);
            Assert.DoesNotContain(data.Events, e => e.Kind != "board");
        }
    }

    [Fact]
    public void UnavailableSourcesDoNotInventReachabilityOrWorkerActivity()
    {
        var old = Parse(inventory: Inventory.Replace("11:59:59", "10:30:00"));
        Assert.Null(Assert.Single(old.Machines, m => m.Name == "Birch").Reachable);
        var onlyBoard = Parse(inventory: "{");
        Assert.DoesNotContain(onlyBoard.Machines, m => m.Reachable.HasValue);
        Assert.True(onlyBoard.Tickets[301].Recent);
        var onlyMachines = TeamMapFeed.Parse(51, "{", Inventory, Now);
        Assert.False(onlyMachines.BoardOk);
        Assert.Empty(onlyMachines.Events);
        Assert.True(Assert.Single(onlyMachines.Machines, m => m.Name == "Birch").Reachable);
    }

    [Fact]
    public void PulsesRequireANewRecentEventAndBoardActivityCannotLightAPc()
    {
        var current = Parse();
        var first = TeamMapState.Next(null, current);
        Assert.Empty(first.Flashes);
        Assert.Empty(first.MachineFlashes);
        var prior = current with { At = Now.AddSeconds(-5), Events = current.Events.Where(e => e.Kind != "board").ToArray() };
        var board = TeamMapState.Next(prior, current);
        Assert.Equal(302, Assert.Single(board.Flashes));
        Assert.Empty(board.MachineFlashes);
        Assert.Empty(TeamMapState.Next(current, current).Flashes);

        var turn = new TeamEvent("00000000000000000000000d", 301, Now.AddSeconds(3), "seat", "implement", "running", "Birch");
        var old = new TeamEvent("board:9", 302, Now.AddMinutes(-10), "board", "Claimed");
        var next = current with { At = Now.AddSeconds(5), Events = [turn, .. current.Events, old] };
        var updated = TeamMapState.Next(current, next);
        Assert.Equal(301, Assert.Single(updated.Flashes));
        Assert.Equal("Birch", Assert.Single(updated.MachineFlashes));
        Assert.Empty(TeamMapState.Next(next, next).MachineFlashes);
    }

    private static TaskItem Card(int id, string name) => new()
    {
        Id = id, Name = name, Status = WorkStatus.InProgress,
        Assignee = "Sample worker", Feature = new Feature { Name = "Feature", ProjectId = 51 },
    };

    private static async Task RenderAsync(TeamMapState team, RenderFragment content, Func<string,Task> verify)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent<CascadingValue<TeamMapState>>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Value"] = team, ["ChildContent"] = content
                }));
            await root.QuiescenceTask;
            await verify(root.ToHtmlString());
        });
    }

    [Fact]
    public async Task DelayedStatusChangePulsesItsOwnRowEvenBehindANewerClaim()
    {
        var data = Parse();
        var claim = new TeamEvent("000000000000000000000009", 302, Now, "claim", "claim");
        var change = new TeamEvent("board:8", 302, Now.AddSeconds(-7), "board", "StatusChanged", "Review");
        var previous = data with { At = Now.AddSeconds(-5), Events = [] };
        var current = data with { Events = [claim, change] };
        await RenderAsync(TeamMapState.Next(previous, current), builder =>
        {
            builder.OpenComponent<TeamMapView>(0);
            builder.AddAttribute(1, nameof(TeamMapView.ProjectId), 51);
            builder.AddAttribute(2, nameof(TeamMapView.Tasks), new[] { Card(302, "Other") });
            builder.CloseComponent();
        }, html =>
        {
            var doc = new HtmlParser().ParseDocument(html);
            var row = Assert.Single(doc.QuerySelectorAll(".entry"), e => e.QuerySelector(".pulse") != null);
            Assert.Contains("Status changed", row.TextContent);
            Assert.NotNull(doc.QuerySelector("[data-testid='team-task-302'] .pulse"));
            Assert.Null(doc.QuerySelector(".pc .pulse"));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task RendersMachinesAndOpensOnlyTheRequestedBoardTicket()
    {
        var cards = new[] { Card(301, "Sample <unsafe>"), Card(302, "Other") };
        TeamMapView? map = null;
        var opened = new List<int>();
        await RenderAsync(TeamMapState.Next(null, Parse()), builder =>
        {
            builder.OpenComponent<TeamMapView>(0);
            builder.AddAttribute(1, nameof(TeamMapView.ProjectId), 51);
            builder.AddAttribute(2, nameof(TeamMapView.Tasks), cards);
            builder.AddAttribute(3, nameof(TeamMapView.OnOpenTask), EventCallback.Factory.Create<int>(this, opened.Add));
            builder.AddComponentReferenceCapture(4, instance => map = (TeamMapView)instance);
            builder.CloseComponent();
        }, async html =>
        {
            var doc = new HtmlParser().ParseDocument(html);
            Assert.NotNull(doc.QuerySelector("[data-testid='team-map']"));
            Assert.NotNull(doc.QuerySelector("[data-testid='team-pc-Birch']"));
            Assert.NotNull(doc.QuerySelector("[data-testid='team-task-301']"));
            Assert.Null(doc.QuerySelector("unsafe"));
            Assert.NotNull(map);
            await map.OpenTaskAsync(301);
            await map.OpenTaskAsync(900);
            Assert.Equal(new[] { 301 }, opened);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RendersBoardAndDetailLightsWithoutClaimingAPcForABoardEvent(bool compact)
    {
        var data = Parse();
        var previous = data with { At = Now.AddSeconds(-5), Events = data.Events.Where(e => e.Kind != "board").ToArray() };
        await RenderAsync(TeamMapState.Next(previous, data), builder =>
        {
            builder.OpenComponent<TeamTicket>(0);
            builder.AddAttribute(1, nameof(TeamTicket.Item), Card(302, "Other"));
            builder.AddAttribute(2, nameof(TeamTicket.Compact), compact);
            builder.CloseComponent();
        }, html =>
        {
            var doc = new HtmlParser().ParseDocument(html);
            var light = doc.QuerySelector("[data-testid='team-light-302']");
            Assert.NotNull(light);
            Assert.Contains("tm-flash", light.ClassList);
            if (!compact)
            {
                Assert.NotNull(doc.QuerySelector("[data-testid='team-ticket-302']"));
                var href = Assert.Single(doc.QuerySelectorAll("a"), a =>
                    a.GetAttribute("href")?.Contains("project=51&task=302#gsd", StringComparison.Ordinal) == true);
                Assert.Equal(TeamMapState.FleetUrl(302), href.GetAttribute("href"));
                Assert.Contains("No PC observed", doc.Body!.TextContent);
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task TicketShowsRealExecutionMetadataOnlyInsideTheMatchingProject()
    {
        var item = Card(301, "Test");
        var unrelated = Card(301, "Other project");
        unrelated.Feature.ProjectId = 99;
        await RenderAsync(TeamMapState.Next(null, Parse()), builder =>
        {
            foreach (var card in new[] { item, unrelated })
            {
                builder.OpenComponent<TeamTicket>(0);
                builder.AddAttribute(1, nameof(TeamTicket.Item), card);
                builder.CloseComponent();
            }
        }, html =>
        {
            var doc = new HtmlParser().ParseDocument(html);
            var detail = Assert.Single(doc.QuerySelectorAll("[data-testid='team-ticket-301']"));
            Assert.Contains("Birch", detail.TextContent);
            Assert.Contains("codex", detail.TextContent);
            Assert.Contains("opus", detail.TextContent);
            Assert.Contains("abcdef123456", detail.TextContent);
            Assert.Contains("3333333333333333", detail.TextContent);
            Assert.DoesNotContain("PRIVATE-", html);
            Assert.DoesNotContain("tm-flash", html);
            return Task.CompletedTask;
        });
    }
    [Fact]
    public void NewerFailedCheckAndSensitiveEndpointsAreHandledWithoutCreditingAnOldPass()
    {
        var feed = Feed();
        var events = feed["telemetry"]!["events"]!.AsArray();
        var failed = events[2]!.DeepClone();
        failed["id"] = "aaaaaaaaaaaaaaaaaaaaaaaa";
        failed["at"] = Now.AddSeconds(-1).ToUnixTimeMilliseconds();
        failed["state"] = "failed";
        failed["exitCode"] = 1;
        failed["ref"] = "123456abcdef";
        events.Add(failed);
        foreach (var item in events)
            if (item!["kind"]!.GetValue<string>() == "message")
                item["from"] = "AKIA" + new string('Z', 16);
        var result = Parse(feed);
        Assert.Equal("failed", result.Events.First(e => e.Kind == "check").State);
        Assert.DoesNotContain(result.Events, e => e.Kind == "message");
    }

    [Fact]
    public async Task ControlCenterFollowsBoardAndRejectsAConflictingRun()
    {
        var data = Feed();
        data["projectId"] = 10;
        var card = Card(301, "Check scoped agents");
        card.Feature.ProjectId = 10;
        var board = TeamMapFeed.Parse(10, data.ToJsonString(), Inventory, Now);
        Assert.True(board.RunOk);
        Assert.True(board.BoardOk);
        Assert.False(TeamMapFeed.Parse(51, data.ToJsonString(), Inventory, Now).BoardOk);
        Assert.Equal("https://gsd.heystack.studio/#kanban/10", GsdLinks.Import(10));
        Assert.Throws<ArgumentOutOfRangeException>(() => GsdLinks.Fleet(-1));
        await RenderAsync(TeamMapState.Next(null, board), builder =>
        {
            builder.OpenComponent<TeamMapView>(0);
            builder.AddAttribute(1, nameof(TeamMapView.ProjectId), 10);
            builder.AddAttribute(2, nameof(TeamMapView.Tasks), new[] { card });
            builder.CloseComponent();
        }, html =>
        {
            var doc = new HtmlParser().ParseDocument(html);
            Assert.NotNull(doc.QuerySelector("[data-testid='gsd-control']"));
            Assert.Contains(doc.QuerySelectorAll("a"), a => a.GetAttribute("href") == GsdLinks.Launch(board.PlanId!));
            Assert.Contains(doc.QuerySelectorAll("a"), a => a.GetAttribute("href") == GsdLinks.Fleet(10));
            Assert.Contains("Trace #301", doc.Body!.TextContent);
            return Task.CompletedTask;
        });
        data["gsd"]!["runStatus"] = "ready";
        data["telemetry"]!["status"] = "ready";
        Assert.Null(TeamMapFeed.Parse(10, data.ToJsonString(), Inventory, Now).Staged);
        data["gsd"]!["staged"] = true;
        Assert.True(TeamMapFeed.Parse(10, data.ToJsonString(), Inventory, Now).Staged);
        data["gsd"]!["staged"] = false;
        Assert.False(TeamMapFeed.Parse(10, data.ToJsonString(), Inventory, Now).Staged);
        data["gsd"]!["conflict"] = true;
        var conflict = TeamMapFeed.Parse(10, data.ToJsonString(), Inventory, Now);
        Assert.False(conflict.RunOk);
        Assert.Equal("Competing plans", conflict.PlanIssue);
        Assert.Null(conflict.PlanId);
        Assert.Empty(conflict.Tickets);
    }
}
