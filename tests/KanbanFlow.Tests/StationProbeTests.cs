using System.Text.Json;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class StationProbeTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private static TeamSnapshot Read(object data) => TeamMapFeed.Parse(51, null, JsonSerializer.Serialize(data), Now);

    [Theory]
    [InlineData("running", "opus", "opus")]
    [InlineData("stopped", "opus", "opus")]
    [InlineData("stopped", "codex", null)]
    [InlineData("running", "PRIVATE_PROFILE", null)]
    [InlineData("running", "sk-PRIVATE", null)]
    [InlineData("running", null, null)]
    public void ReviewerTurnKeepsItsOwnReportedModelAndStopState(string state, string? modelId, string? expected)
    {
        var at = Now.ToUnixTimeMilliseconds();
        var status = state == "stopped" ? "blocked" : "running";
        var feed = TeamMapFeed.Parse(51, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, projectId = 51, now = at, boardOk = true, boardAt = at,
            gsd = new { id = "aaaaaaaa-bbb", status = "fresh", at, runStatus = status },
            cards = new[] { new { id = 81, observation = new
            {
                gsdTaskId = "T1",
                worker = new { pc = "ReviewerHost", station = "ReviewerPC", pairing = "0123456789abcdef",
                    attemptId = 2, modelId, stage = "review", state, at }
            } } },
            telemetry = new
            {
                status, attempt = 2, heartbeat = at, events = Array.Empty<object>(),
                members = new[] { new { taskId = 81, worker = "codex", reviewer = "opus", pc = "WorkerPC" } }
            }
        }), JsonSerializer.Serialize(new { generated = Now, pcs = new[] { new { name = "ReviewerPC", reachable = true } } }), Now);
        var ticket = feed.Tickets[81];
        Assert.Equal("codex", ticket.Worker);
        Assert.Equal("opus", ticket.Reviewer);
        Assert.Equal("ReviewerPC", ticket.Pc);
        Assert.Equal("review", ticket.Stage);
        Assert.Equal(expected, ticket.ObservedModel);
        Assert.Equal(state, ticket.State);
        Assert.Equal(state == "stopped", StationLogic.Failed(ticket));
        Assert.Equal(state == "running", ticket.Recent);
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(feed));
    }

    private const string Inventory = """
        {
          "generated":"2026-01-15T11:59:59.0000000+00:00",
          "summary":{"manualCheckAt":"2026-01-15T11:59:12Z"},
          "pcs":[{"name":"NodeA","reachable":true,"probeSec":2.8,
            "freeMemGB":7.5,"diskFreeGB":87,"codexRuns":2,"claudeRuns":1,"rosterCount":3,
            "address":"100.105.111.1","user":"PRIVATE-USER","reach":"PRIVATE-PROBE",
            "tasks":[{"name":"PRIVATE-SCHEDULE"}],"specs":{"cores":8,"threads":16,"ramGB":32,"cpu":"PRIVATE-CPU"},
            "lanes":[
              {"name":"Build","state":"working","pr":"101","card":"PRIVATE-TITLE","last":"PRIVATE-COMMAND"},
              {"name":"Checks","state":"finishing","inRoster":false,"issue":72},
              {"name":"Standby","state":"idle","inRoster":true,"pr":42,"lastCard":"PRIVATE-CARD"},
              {"name":"Retired","state":"stopped","inRoster":false},
              {"name":"Old","state":"idle","inRoster":true,"staleCard":true},
              {"name":"<PRIVATE-SCRIPT>","state":"working"}]}],
          "vms":[{"name":"NodeA","power":"Running","vcpus":4,"memGB":16,"reachable":true,"slots":[
            {"slot":"1","pr":102,"stale":false,"refreshedMin":1,"head":"PRIVATE-HEAD"},
            {"slot":2,"pr":"103","stale":true}]}]
        }
        """;

    [Fact]
    public void TaskSchedulesAndVmErrorsRemainIndependentOfWorkLanes()
    {
        var feed = Read(new
        {
            generated = Now,
            errors = new[] { "VMs: no VM ids PRIVATE DETAILS" },
            pcs = new[] { new { name = "GamingPC", reachable = true, tasks = new[]
            {
                new { name = "Queue", state = "Running", result = "0x41301" },
                new { name = "Disabled", state = "Disabled", result = "0x1" },
                new { name = "Deploy", state = "Ready", result = "0x1" },
                new { name = "PRIVATE COMMAND", state = "Ready", result = "0x0" }
            } } }
        });
        Assert.True(feed.VmReadFailed);
        var machine = Assert.Single(feed.Machines);
        Assert.Empty(machine.Lanes);
        Assert.Equal(new[] { "running", "disabled", "failed" }, machine.Scheduled.Select(t => t.State));
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(feed));
    }

    [Fact]
    public void ScheduledCollectionCannotSatisfyAnExplicitCheck()
    {
        var old = Now.AddSeconds(-50);
        Assert.False(StationLogic.NewMeasurement(Now, old, old, old, Now.AddSeconds(20)));
        Assert.False(StationLogic.NewMeasurement(Now, old, old, Now.AddSeconds(-2), Now.AddSeconds(-1)));
        Assert.False(StationLogic.NewMeasurement(Now, old, old, Now.AddSeconds(1), null));
        Assert.True(StationLogic.NewMeasurement(Now, old, old, Now, Now.AddSeconds(30)));
    }

    [Fact]
    public void AliasMustIdentifyExactlyOneMachine()
    {
        var plan = new StationPlan(new Dictionary<string, StationConfig>
            { ["pc:Dell"] = new("pc:Dell", Alias: "Joels-Dell7720") }, new Dictionary<int, string>());
        var pc = new TeamMachine("Dell", true);
        var vm = pc with { IsVm = true, Reachable = null };
        Assert.Null(StationLogic.ObservedKey("Dell", [vm], plan));
        Assert.Equal(pc.Key, StationLogic.ObservedKey("joels-dell7720", [pc, vm], plan));
        Assert.Null(StationLogic.ObservedKey("Joels-Dell7720", [pc, new("Joels-Dell7720", true)], plan));
    }

    [Fact]
    public void FreshProbeRetainsOnlyBoundedMetricsAndNumericWorkReferences()
    {
        var feed = TeamMapFeed.Parse(51, null, Inventory, Now);
        var pc = Assert.Single(feed.Machines, m => !m.IsVm);
        Assert.Equal("pc:NodeA", pc.Key);
        Assert.True(pc.Reachable);
        Assert.Equal(Now.AddSeconds(-1), pc.SampleAt);
        Assert.Equal(Now.AddSeconds(-48), feed.ManualCheckAt);
        Assert.Equal(8, pc.Cores);
        Assert.Equal(16, pc.Threads);
        Assert.Equal(32d, pc.RamGb);
        Assert.Equal(7.5d, pc.FreeGb);
        Assert.Equal(87d, pc.DiskGb);
        Assert.Equal(2.8d, pc.ProbeSeconds);
        Assert.Equal(2, pc.CodexRuns);
        Assert.Equal(1, pc.ClaudeRuns);
        Assert.Equal(3, pc.Roster);
        Assert.Collection(pc.Lanes,
            lane => Assert.Equal(new FleetLane("Build", "working", "PR #101"), lane),
            lane => Assert.Equal(new FleetLane("Checks", "finishing", "Issue #72"), lane),
            lane => Assert.Equal(new FleetLane("Standby", "idle"), lane),
            lane => Assert.Equal(new FleetLane("Old", "stale"), lane));
        var serialized = JsonSerializer.Serialize(feed);
        Assert.DoesNotContain("PRIVATE", serialized);
        Assert.DoesNotContain("100.105.111.1", serialized);
    }

    [Fact]
    public void AzureReportsPowerAndGateLeasesSeparatelyFromPcWorkers()
    {
        var feed = TeamMapFeed.Parse(51, null, Inventory, Now);
        var vm = Assert.Single(feed.Machines, m => m.IsVm);
        Assert.Equal("vm:NodeA", vm.Key);
        Assert.Null(vm.Reachable);
        Assert.Equal("running", vm.Power);
        Assert.Equal(4, vm.Threads);
        Assert.Equal(16d, vm.RamGb);
        Assert.Null(vm.FreeGb);
        Assert.Null(vm.Roster);
        Assert.Collection(vm.Lanes,
            lane => Assert.Equal(new FleetLane("Slot 1", "working", "PR #102"), lane),
            lane => Assert.Equal(new FleetLane("Slot 2", "stale", "PR #103"), lane));
    }

    [Theory]
    [InlineData(181)]
    [InlineData(-10)]
    public void StaleOrFutureInventoryHasNoDiagnosticOrActivityClaims(int seconds)
    {
        var feed = TeamMapFeed.Parse(51, null, Inventory, Now.AddSeconds(seconds));
        Assert.Null(feed.ManualCheckAt);
        Assert.Equal(2, feed.Machines.Count);
        Assert.All(feed.Machines, m =>
        {
            Assert.Null(m.Reachable);
            Assert.Null(m.Power);
            Assert.Null(m.SampleAt);
            Assert.Null(m.RamGb);
            Assert.Empty(m.Lanes);
        });
    }

    [Fact]
    public void DuplicateIdentitiesLoseWorkAndHardwareButPreserveTheSeparateVmNamespace()
    {
        var a = new { name = "Birch", reachable = true, specs = new { threads = 8 }, codexRuns = 2 };
        var vm = new { name = "Birch", power = "running", memGB = 24 };
        var feed = Read(new { generated = Now, pcs = new[] { a, a with { name = "BIRCH" } }, vms = new[] { vm } });
        var pc = Assert.Single(feed.Machines, m => !m.IsVm);
        Assert.Null(pc.Reachable);
        Assert.Null(pc.CodexRuns);
        Assert.Null(pc.Threads);
        Assert.Null(pc.SampleAt);
        Assert.Equal("running", Assert.Single(feed.Machines, m => m.IsVm).Power);
        var duplicate = Assert.Single(Read(new { generated = Now, vms = new[] { vm, vm } }).Machines);
        Assert.True(duplicate.IsVm);
        Assert.Null(duplicate.Power);
        Assert.Null(duplicate.RamGb);
    }

    [Fact]
    public void OfflineMachinesIgnoreOldActivityAndLastGoodHardware()
    {
        var old = new { specs = new { threads = 8 }, lanes = new[] { new { name = "Work", state = "working" } } };
        var feed = Read(new
        {
            generated = Now,
            pcs = new[] { new { name = "Box", reachable = false, lastGood = old, old.lanes, codexRuns = 3 } },
            vms = new[] { new { name = "Cloud", power = "deallocated", slots = new[] { new { slot = 1, pr = 3, stale = false } } } }
        });
        Assert.False(feed.Machines[0].Reachable);
        Assert.Null(feed.Machines[0].Threads);
        Assert.Null(feed.Machines[0].CodexRuns);
        Assert.Equal("deallocated", feed.Machines[1].Power);
        Assert.All(feed.Machines, m => Assert.Empty(m.Lanes));
    }

    [Fact]
    public void InvalidMetricsCannotCreateCapacityOrManualCheckAcknowledgements()
    {
        var feed = Read(new
        {
            generated = Now,
            summary = new { manualCheckAt = Now.AddSeconds(5) },
            pcs = new[] { new { name = "Box", reachable = true, specs = new { threads = -4, ramGB = 8 },
                freeMemGB = 20, diskFreeGB = -1, probeSec = "private", codexRuns = -2,
                lanes = new[] { new { name = "Lane", state = "working", pr = "<PRIVATE>" } } } }
        });
        var pc = Assert.Single(feed.Machines);
        Assert.Null(feed.ManualCheckAt);
        Assert.Null(pc.Threads);
        Assert.Null(pc.FreeGb);
        Assert.Null(pc.DiskGb);
        Assert.Null(pc.ProbeSeconds);
        Assert.Null(pc.CodexRuns);
        Assert.Null(Assert.Single(pc.Lanes).Reference);
    }

    [Fact]
    public void DuplicateAndExpiredLeasesCannotInflateBusyCounts()
    {
        var item = new { slot = 1, pr = 8, stale = false, refreshedMin = 1 };
        var vm = new { name = "Gate", power = "running",
            slots = new[] { item, item with { pr = 42 }, item with { slot = 2, refreshedMin = 11 } } };
        var machine = Assert.Single(Read(new { generated = Now, vms = new[] { vm } }).Machines);
        Assert.Collection(machine.Lanes,
            lane => Assert.Equal(new FleetLane("Slot 1", "unknown"), lane),
            lane => Assert.Equal(new FleetLane("Slot 2", "stale", "PR #8"), lane));
    }

    [Fact]
    public void ProjectsShareHardwareButMismatchedOrInvalidScopesCannotSupplyDiagnostics()
    {
        var other = TeamMapFeed.Parse(12, null, Inventory, Now);
        Assert.Equal("pc:NodeA", Assert.Single(other.Machines, m => !m.IsVm).Key);
        Assert.Equal(Now.AddSeconds(-48), other.ManualCheckAt);
        Assert.Empty(other.Tickets);
        Assert.Empty(other.Events);
        Assert.False(other.RunOk);
        var mismatch = TeamMapFeed.Parse(12, JsonSerializer.Serialize(new { projectId = 51, schemaVersion = 1 }), Inventory, Now);
        Assert.Empty(mismatch.Machines);
        Assert.Null(mismatch.ManualCheckAt);
        Assert.Empty(TeamMapFeed.Parse(0, null, Inventory, Now).Machines);
    }

    [Fact]
    public async Task CancelledRefreshNeverSendsARequest()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TeamMapFeed.RequestCheckAsync(source.Token));
    }
}
