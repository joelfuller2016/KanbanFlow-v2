using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests;

public sealed class FleetWorkerTests
{
    [Fact]
    public void AzureVmListParsesPowerWithoutThrowingOnGarbage()
    {
        var at = DateTimeOffset.Parse("2026-12-26T01:00:00Z");
        var machines = AzureVmDiscovery.Parse("""
            [{"name":"brew-vm-1","powerState":"VM running"},{"name":"brew-vm-2","powerState":"VM deallocated"}]
            """, at);
        Assert.Equal(2, machines.Count);
        Assert.All(machines, m => Assert.True(m.IsVm));
        Assert.Equal("running", machines[0].Power);
        Assert.Equal("deallocated", machines[1].Power);
        Assert.Empty(AzureVmDiscovery.Parse("[]", at));
        Assert.Empty(AzureVmDiscovery.Parse("", at));
        Assert.Equal("running", AzureVmDiscovery.NormalizePower("PowerState/running"));
    }

    [Fact]
    public void AzureCliLaunchUsesCmdOnWindowsAndAzOnUnix()
    {
        const string subscription = "0f9f9e58-df30-420b-b802-3bc0493508ac";
        var windows = AzureVmDiscovery.CreateAzStartInfo(subscription, windows: true);
        Assert.Equal("cmd.exe", windows.FileName);
        Assert.Equal($"/d /s /c \"az vm list -d --subscription {subscription} -o json\"", windows.Arguments);
        Assert.False(windows.UseShellExecute);
        Assert.True(windows.RedirectStandardOutput);

        var unix = AzureVmDiscovery.CreateAzStartInfo(subscription, windows: false);
        Assert.Equal("az", unix.FileName);
        Assert.Equal(["vm", "list", "-d", "--subscription", subscription, "-o", "json"], unix.ArgumentList);
        Assert.False(unix.UseShellExecute);
    }

    [Fact]
    public void CapacityUsesLanesHeartbeatsAndNeverReportsZeroOverZeroWhenLanesExist()
    {
        var gaming = new TeamMachine("GamingPC", true)
        {
            SampleAt = DateTimeOffset.UtcNow,
            Lanes = [new("a", "idle"), new("b", "working"), new("c", "idle"), new("d", "idle"), new("e", "idle"), new("f", "idle")]
        };
        var busy = FleetCapacity.Busy(gaming, 0);
        var max = FleetCapacity.Max(gaming, configuredLimit: 0, estimate: 0);
        Assert.Equal(1, busy);
        Assert.Equal(6, max);
        Assert.Equal("1/6 slots", FleetCapacity.Label(busy, max));

        var heartbeat = gaming with { FromHeartbeat = true, CurrentCardId = 1839, ClaudeRuns = 1, Lanes = [] };
        Assert.Equal(1, FleetCapacity.Busy(heartbeat, 0));
        Assert.Equal("1/1 slots", FleetCapacity.Label(1, FleetCapacity.Max(heartbeat, null, null)));
    }

    [Fact]
    public async Task HeartbeatPersistsMachineMetricsAndMarksFreshRowsOnline()
    {
        using var factory = new SqliteFileTestFactory();
        var options = new FleetWorkerOptions();
        var store = new FleetHeartbeatStore(factory, TimeProvider.System, options);
        var row = await store.RecordAsync(new FleetHeartbeatRequest(
            "GamingPC", 41.5, 18.2, 120, 1, 2, "cursor/work", 1839, "GamingPC-worker", false, "ok", null), default);
        Assert.Equal("GamingPC", row.MachineName);
        Assert.Equal(1839, row.CardId);
        Assert.True(store.IsFresh(row, DateTimeOffset.UtcNow));

        var listed = await store.ListAsync(default);
        Assert.Single(listed);
        await Assert.ThrowsAsync<ValidationException>(() => store.RecordAsync(
            new FleetHeartbeatRequest("bad name", 1, 1, 1, 0, 0, null, null, null, null, null, null), default));
    }

    [Fact]
    public async Task HeartbeatStoreTreatsMachineNamesAsCaseInsensitiveAndKeepsTheNewestRow()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var options = new FleetWorkerOptions { AzureVmDiscoveryEnabled = false };
        var store = new FleetHeartbeatStore(factory, clock, options);
        await store.RecordAsync(new FleetHeartbeatRequest(
            "GamingPC", 10, 8, 40, 1, 0, "old/branch", 1700, "worker", false, "ok", null), default);

        clock.Advance(TimeSpan.FromSeconds(5));
        var updated = await store.RecordAsync(new FleetHeartbeatRequest(
            "gamingpc", 77, 3, 12, 2, 1, "new/branch", 1839, "worker", true, "rate-limited", null), default);
        Assert.Equal("GamingPC", updated.MachineName);
        Assert.Equal(77, updated.CpuPercent);
        Assert.Equal(1839, updated.CardId);

        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(1, await db.FleetPcHeartbeats.CountAsync());
            db.FleetPcHeartbeats.Add(new FleetPcHeartbeat
            {
                MachineName = "gamingpc",
                CpuPercent = 5,
                ClaudeProcesses = 0,
                CodexProcesses = 0,
                CardId = 1600,
                ReceivedAt = clock.GetUtcNow().UtcDateTime.AddSeconds(-20)
            });
            await db.SaveChangesAsync();
        }

        var listed = await store.ListAsync(default);
        var kept = Assert.Single(listed);
        Assert.Equal("GamingPC", kept.MachineName);
        Assert.Equal(77, kept.CpuPercent);
        Assert.Equal(1839, kept.CardId);

        var azure = new AzureVmDiscovery(options, LoggerFactory.Create(_ => { }).CreateLogger<AzureVmDiscovery>());
        var composer = new FleetLiveComposer(store, azure, clock, factory, options);
        var snapshot = await composer.OverlayAsync(TeamSnapshot.Empty(11), default);
        var machine = Assert.Single(snapshot.Machines);
        Assert.Equal(77, machine.CpuPercent);
        Assert.Equal(1839, machine.CurrentCardId);
        Assert.True(machine.RateLimited);
    }

    [Fact]
    public async Task ComposerOverlaysHeartbeatJobsOntoFleetEvenWithoutTheDaemon()
    {
        using var factory = new SqliteFileTestFactory();
        var options = new FleetWorkerOptions { AzureVmDiscoveryEnabled = false };
        var store = new FleetHeartbeatStore(factory, TimeProvider.System, options);
        await store.RecordAsync(new FleetHeartbeatRequest(
            "T00FJLE", 12, 9.5, 80, 0, 1, "feat/lease", 1841, "worker", false, null, null), default);
        var azure = new AzureVmDiscovery(options, LoggerFactory.Create(_ => { }).CreateLogger<AzureVmDiscovery>());
        var composer = new FleetLiveComposer(store, azure, TimeProvider.System, factory, options);
        var snapshot = await composer.OverlayAsync(TeamSnapshot.Empty(11), default);
        var machine = Assert.Single(snapshot.Machines);
        Assert.Equal("T00FJLE", machine.Name);
        Assert.True(machine.Reachable);
        Assert.Equal(1841, machine.CurrentCardId);
        Assert.Equal(9.5, machine.FreeGb);
        Assert.True(machine.FromHeartbeat);
    }

    [Fact]
    public async Task ComposerIgnoresHeartbeatTelemetryOlderThanNinetySeconds()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var options = new FleetWorkerOptions { AzureVmDiscoveryEnabled = false };
        var store = new FleetHeartbeatStore(factory, clock, options);
        await store.RecordAsync(new FleetHeartbeatRequest(
            "GamingPC", 88, 4, 20, 3, 2, "stale/branch", 1839, "worker", false, null, null), default);

        clock.Advance(TimeSpan.FromSeconds(91));
        var azure = new AzureVmDiscovery(options, LoggerFactory.Create(_ => { }).CreateLogger<AzureVmDiscovery>());
        var composer = new FleetLiveComposer(store, azure, clock, factory, options);

        var inventory = TeamSnapshot.Empty(11) with
        {
            Machines =
            [
                new TeamMachine("GamingPC", true)
                {
                    CpuPercent = 12, FreeGb = 18, ClaudeRuns = 1, CodexRuns = 0, CurrentCardId = 1700
                }
            ]
        };
        var overlaid = await composer.OverlayAsync(inventory, default);
        var live = Assert.Single(overlaid.Machines);
        Assert.True(live.Reachable);
        Assert.Equal(12, live.CpuPercent);
        Assert.Equal(18, live.FreeGb);
        Assert.Equal(1, live.ClaudeRuns);
        Assert.Equal(0, live.CodexRuns);
        Assert.Equal(1700, live.CurrentCardId);
        Assert.False(live.FromHeartbeat);

        var orphan = await composer.OverlayAsync(TeamSnapshot.Empty(11), default);
        var staleOnly = Assert.Single(orphan.Machines);
        Assert.Equal("GamingPC", staleOnly.Name);
        Assert.False(staleOnly.Reachable);
        Assert.Equal(0, staleOnly.ClaudeRuns);
        Assert.Equal(0, staleOnly.CodexRuns);
        Assert.Null(staleOnly.CurrentCardId);
        Assert.Equal(0, FleetCapacity.Busy(staleOnly, 0));
        Assert.Contains(orphan.Attention, a => a.Contains("GamingPC is offline", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ComposerMarksVmReadFailedWhenDiscoveryFailsAfterCachingVms()
    {
        using var factory = new SqliteFileTestFactory();
        var options = new FleetWorkerOptions { AzureVmDiscoveryEnabled = false };
        var store = new FleetHeartbeatStore(factory, TimeProvider.System, options);
        var azure = new AzureVmDiscovery(options, LoggerFactory.Create(_ => { }).CreateLogger<AzureVmDiscovery>());
        azure.ReplaceSnapshot(new AzureVmDiscoverySnapshot(
            DateTimeOffset.Parse("2026-12-26T01:00:00Z"),
            [new TeamMachine("BrewVm", true) { IsVm = true, Power = "running" }],
            null));
        azure.ReplaceSnapshot(azure.Current with { Warning = "Azure CLI is not signed in." });

        var composer = new FleetLiveComposer(store, azure, TimeProvider.System, factory, options);
        var snapshot = await composer.OverlayAsync(TeamSnapshot.Empty(11), default);
        Assert.True(snapshot.VmReadFailed);
        Assert.Equal("Azure CLI is not signed in.", snapshot.VmWarning);
        Assert.Contains(snapshot.Machines, m => m.Name == "BrewVm" && m.IsVm);
        Assert.Contains(snapshot.Attention, a => a.Contains("Azure CLI is not signed in.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GitHubCacheServesTheSameSnapshotInsideSixtySecondsAndKeepsStaleDataOnFailure()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            """[{"number":7,"title":"Lease work","html_url":"https://github.com/brew/topia/pull/7","draft":false,"head":{"ref":"feat/lease","sha":"abc123"},"user":{"login":"joel"}}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");

        var cache = CreateGitHubCache(client, clock);
        var first = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(first.Cache.Stale);
        Assert.Equal(7, Assert.Single(first.Pulls).Number);
        Assert.Equal("verify", Assert.Single(first.Checks).Name);
        Assert.Equal("src/KanbanFlow/Program.cs", Assert.Single(first.PathLocks).Path);
        Assert.Equal(3, client.Calls);

        var second = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.Equal(3, client.Calls);
        Assert.Equal(first.Cache.CachedAt, second.Cache.CachedAt);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.FailNext = true;
        var stale = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(stale.Cache.Stale);
        Assert.Equal("GitHub could not be reached.", stale.Cache.Error);
        Assert.DoesNotContain("token", stale.Cache.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Single(stale.Pulls);
    }

    [Fact]
    public async Task GitHubCacheBacksOffFailedRefreshesWhenACompleteSnapshotIsRetained()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            """[{"number":7,"title":"Lease work","html_url":"https://github.com/brew/topia/pull/7","draft":false,"head":{"ref":"feat/lease","sha":"abc123"},"user":{"login":"joel"}}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");

        var cache = CreateGitHubCache(client, clock, new FleetWorkerOptions { GitHubNegativeCacheTtl = TimeSpan.FromSeconds(15) });
        var first = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(first.Cache.Stale);
        Assert.Equal(3, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.FailNext = true;
        var stale = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(stale.Cache.Stale);
        Assert.Equal(first.Cache.CachedAt, stale.Cache.CachedAt);
        Assert.Equal(4, client.Calls);

        var duringBackoff = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(duringBackoff.Cache.Stale);
        Assert.Equal(first.Cache.CachedAt, duringBackoff.Cache.CachedAt);
        Assert.Equal(4, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.FailNext = false;
        client.RateLimitNext = TimeSpan.FromSeconds(40);
        var limited = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(limited.Cache.Stale);
        Assert.Equal(5, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(20));
        var stillLimited = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(stillLimited.Cache.Stale);
        Assert.Equal(5, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(21));
        client.RateLimitNext = null;
        var recovered = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(recovered.Cache.Stale);
        Assert.Equal(8, client.Calls);
    }

    [Fact]
    public async Task GitHubCacheStartsBackoffWhenASlowRefreshFails()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            """[{"number":7,"title":"Lease work","html_url":"https://github.com/brew/topia/pull/7","draft":false,"head":{"ref":"feat/lease","sha":"abc123"},"user":{"login":"joel"}}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");

        var cache = CreateGitHubCache(client, clock);
        var first = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(first.Cache.Stale);
        Assert.Equal(clock.GetUtcNow(), first.Cache.CachedAt);
        Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(60), first.Cache.ExpiresAt);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.FailNext = true;
        client.BeforeGet = () => clock.Advance(TimeSpan.FromSeconds(90));
        var stale = await cache.GetSnapshotAsync("brew", "topia", default);
        var failedAt = clock.GetUtcNow();
        Assert.True(stale.Cache.Stale);
        Assert.Equal(first.Cache.CachedAt, stale.Cache.CachedAt);
        Assert.Equal(failedAt + GitHubReadCache.FailureBackoffDelay, stale.Cache.ExpiresAt);
        Assert.Equal(4, client.Calls);

        var duringBackoff = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(duringBackoff.Cache.Stale);
        Assert.Equal(4, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(59));
        var stillBackingOff = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(stillBackingOff.Cache.Stale);
        Assert.Equal(4, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(2));
        client.FailNext = false;
        client.BeforeGet = () => clock.Advance(TimeSpan.FromSeconds(45));
        var recovered = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(recovered.Cache.Stale);
        Assert.Equal(clock.GetUtcNow(), recovered.Cache.CachedAt);
        Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(60), recovered.Cache.ExpiresAt);
        Assert.True(client.Calls > 4);
    }

    [Fact]
    public async Task GitHubCacheKeepsTheCompleteSnapshotWhenAPartialRefreshFails()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            """[{"number":7,"title":"Lease work","html_url":"https://github.com/brew/topia/pull/7","draft":false,"head":{"ref":"feat/lease","sha":"abc123"},"user":{"login":"joel"}}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");

        var cache = CreateGitHubCache(client, clock);
        var first = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(first.Cache.Stale);
        Assert.Equal("src/KanbanFlow/Program.cs", Assert.Single(first.PathLocks).Path);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.FailUrlContains = "/files";
        var stale = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(stale.Cache.Stale);
        Assert.Equal("GitHub could not be reached.", stale.Cache.Error);
        Assert.Equal("src/KanbanFlow/Program.cs", Assert.Single(stale.PathLocks).Path);
        Assert.Equal("verify", Assert.Single(stale.Checks).Name);
        var callsAfterPartial = client.Calls;

        var duringBackoff = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(duringBackoff.Cache.Stale);
        Assert.Equal(first.Cache.CachedAt, duringBackoff.Cache.CachedAt);
        Assert.Equal("src/KanbanFlow/Program.cs", Assert.Single(duringBackoff.PathLocks).Path);
        Assert.Equal(callsAfterPartial, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.FailUrlContains = null;
        var recovered = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(recovered.Cache.Stale);
        Assert.Equal("src/KanbanFlow/Program.cs", Assert.Single(recovered.PathLocks).Path);
        Assert.True(client.Calls > callsAfterPartial);
    }

    [Fact]
    public async Task GitHubCacheStopsComponentReadsOnRateLimitAndHonorsRetryAfter()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            """[{"number":7,"title":"Lease work","html_url":"https://github.com/brew/topia/pull/7","draft":false,"head":{"ref":"feat/lease","sha":"abc123"},"user":{"login":"joel"}},{"number":8,"title":"Follow-up","html_url":"https://github.com/brew/topia/pull/8","draft":false,"head":{"ref":"feat/follow","sha":"def456"},"user":{"login":"joel"}}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/def456/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/8/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Services/GitHubReadCache.cs"}]""");

        var cache = CreateGitHubCache(client, clock, new FleetWorkerOptions { GitHubNegativeCacheTtl = TimeSpan.FromSeconds(15) });
        var first = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(first.Cache.Stale);
        Assert.Equal(5, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.RateLimitUrlContains = "/commits/abc123/check-runs";
        client.RateLimitRetryAfter = TimeSpan.FromSeconds(40);
        var limited = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(limited.Cache.Stale);
        Assert.Equal(first.Cache.CachedAt, limited.Cache.CachedAt);
        Assert.Equal(2, limited.Pulls.Count);
        Assert.Equal(7, client.Calls);
        Assert.DoesNotContain(client.RequestedUrls.Skip(5), url => url.Contains("/files", StringComparison.Ordinal) || url.Contains("def456", StringComparison.Ordinal) || url.Contains("/pulls/8/", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(20));
        var duringRetryAfter = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(duringRetryAfter.Cache.Stale);
        Assert.Equal(7, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(21));
        client.RateLimitUrlContains = null;
        var recovered = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(recovered.Cache.Stale);
        Assert.Equal(2, recovered.Pulls.Count);
        Assert.True(client.Calls > 7);
    }

    [Fact]
    public async Task GitHubCacheStopsComponentReadsOnForbiddenRateLimitWithoutRetryAfter()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            """[{"number":7,"title":"Lease work","html_url":"https://github.com/brew/topia/pull/7","draft":false,"head":{"ref":"feat/lease","sha":"abc123"},"user":{"login":"joel"}},{"number":8,"title":"Follow-up","html_url":"https://github.com/brew/topia/pull/8","draft":false,"head":{"ref":"feat/follow","sha":"def456"},"user":{"login":"joel"}}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/def456/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/8/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Services/GitHubReadCache.cs"}]""");

        var cache = CreateGitHubCache(client, clock, new FleetWorkerOptions { GitHubNegativeCacheTtl = TimeSpan.FromSeconds(15) });
        var first = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(first.Cache.Stale);
        Assert.Equal(5, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.RateLimitUrlContains = "/commits/abc123/check-runs";
        client.RateLimitStatusCode = 403;
        client.RateLimitRetryAfter = null;
        var limited = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(limited.Cache.Stale);
        Assert.Equal(first.Cache.CachedAt, limited.Cache.CachedAt);
        Assert.Equal(7, client.Calls);
        Assert.DoesNotContain(client.RequestedUrls.Skip(5), url => url.Contains("/files", StringComparison.Ordinal) || url.Contains("def456", StringComparison.Ordinal) || url.Contains("/pulls/8/", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(20));
        var duringFallback = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(duringFallback.Cache.Stale);
        Assert.Equal(7, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(41));
        client.RateLimitUrlContains = null;
        var recovered = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(recovered.Cache.Stale);
        Assert.Equal(2, recovered.Pulls.Count);
        Assert.True(client.Calls > 7);
    }

    [Fact]
    public async Task GitHubHttpClientTreatsForbiddenRateLimitHeadersAsCooldown()
    {
        var reset = DateTimeOffset.UtcNow.AddMinutes(12).ToUnixTimeSeconds();
        var handler = new StubGitHubHandler(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"message":"API rate limit exceeded"}""")
            };
            response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", reset.ToString());
            return response;
        });
        var client = new GitHubHttpReadClient(new StubHttpClientFactory(handler));

        var error = await Assert.ThrowsAsync<GitHubReadException>(() =>
            client.GetAsync("https://api.github.com/repos/brew/topia/pulls", null, default));
        Assert.Equal(403, error.StatusCode);
        Assert.True(error.RateLimited);
        Assert.NotNull(error.RetryAfter);
        Assert.InRange(error.RetryAfter.Value, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(13));
    }

    [Fact]
    public void AzureSubscriptionUsesEnvironmentWhenShippedConfigIsEmpty()
    {
        var empty = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Azure:SubscriptionId"] = ""
        }).Build();
        var fromEnv = FleetWorkerOptions.FromConfiguration(empty, key =>
            key == "AZURE_SUBSCRIPTION_ID" ? "env-subscription" : null);
        Assert.Equal("env-subscription", fromEnv.AzureSubscriptionId);

        var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Azure:SubscriptionId"] = "configured-subscription"
        }).Build();
        var explicitConfig = FleetWorkerOptions.FromConfiguration(configured, key =>
            key == "AZURE_SUBSCRIPTION_ID" ? "env-subscription" : null);
        Assert.Equal("configured-subscription", explicitConfig.AzureSubscriptionId);

        var fallback = FleetWorkerOptions.FromConfiguration(empty, _ => null);
        Assert.Equal(FleetWorkerOptions.DefaultAzureSubscriptionId, fallback.AzureSubscriptionId);
    }

    [Fact]
    public async Task GitHubCacheCoalescesConcurrentRefreshesForTheSameRepo()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient { Delay = TimeSpan.FromMilliseconds(80) };
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            """[{"number":7,"title":"Lease work","html_url":"https://github.com/brew/topia/pull/7","draft":false,"head":{"ref":"feat/lease","sha":"abc123"},"user":{"login":"joel"}}]""");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");

        var cache = CreateGitHubCache(client, clock);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetSnapshotAsync("brew", "topia", default)));
        Assert.All(results, snap =>
        {
            Assert.False(snap.Cache.Stale);
            Assert.Equal(7, Assert.Single(snap.Pulls).Number);
        });
        Assert.Equal(3, client.Calls);
    }

    [Fact]
    public async Task GitHubCacheFollowsPaginationForPullsChecksAndFiles()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        var page1 = "[" + string.Join(",", Enumerable.Range(1, 50).Select(n => PullJson(n, n == 1 ? "abc123" : null))) + "]";
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50", page1);
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50&page=2",
            $"[{PullJson(51, null)}]");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            CheckRunsJson(Enumerable.Range(1, 50).Select(i => $"check-{i}")));
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50&page=2",
            CheckRunsJson(["check-51"]));
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/1/files?per_page=100",
            FilesJson(Enumerable.Range(1, 100).Select(i => $"src/file-{i}.cs")));
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/1/files?per_page=100&page=2",
            FilesJson(["src/file-101.cs"]));
        for (var number = 2; number <= 51; number++)
            client.Enqueue($"https://api.github.com/repos/brew/topia/pulls/{number}/files?per_page=100", "[]");

        var cache = CreateGitHubCache(client, clock);
        var snapshot = await cache.GetSnapshotAsync("brew", "topia", default);

        Assert.False(snapshot.Cache.Stale);
        Assert.Equal(51, snapshot.Pulls.Count);
        Assert.Equal(51, snapshot.Checks.Count);
        Assert.Equal("check-51", snapshot.Checks[^1].Name);
        Assert.Equal(101, snapshot.PathLocks.Count);
        Assert.Contains(snapshot.PathLocks, p => p.Path == "src/file-101.cs");
    }

    [Fact]
    public async Task GitHubCacheKeepsLongFilePathsAndPaginatesFromTheRawPageLength()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        var longPath = "src/" + new string('a', 520) + ".cs";
        var page1 = FilesJson(Enumerable.Range(1, 99).Select(i => $"src/file-{i}.cs").Append(longPath));
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            $"[{PullJson(7, "abc123")}]");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100", page1);
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100&page=2",
            FilesJson(["src/file-101.cs"]));

        var parsed = GitHubReadCache.ParseFiles(page1, new GitHubPullSummary(7, "Lease work", "feat/lease", "abc123", "https://github.com/brew/topia/pull/7", false, "joel"));
        Assert.Equal(100, parsed.RawCount);
        Assert.Contains(parsed.Items, p => p.Path == longPath);

        var cache = CreateGitHubCache(client, clock);
        var snapshot = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(snapshot.Cache.Stale);
        Assert.Equal(101, snapshot.PathLocks.Count);
        Assert.Contains(snapshot.PathLocks, p => p.Path == longPath);
        Assert.Contains(snapshot.PathLocks, p => p.Path == "src/file-101.cs");
        Assert.Contains(client.RequestedUrls, url => url.Contains("page=2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GitHubCacheStopsComponentReadsAfterRepeatedErrorsAndBacksOff()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            "[" + string.Join(",", Enumerable.Range(1, 5).Select(n => PullJson(n, $"sha{n}"))) + "]");
        for (var number = 1; number <= 5; number++)
        {
            client.Enqueue($"https://api.github.com/repos/brew/topia/commits/sha{number}/check-runs?per_page=50",
                """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        }

        var cache = CreateGitHubCache(client, clock);
        var snapshot = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(snapshot.Cache.Stale);
        Assert.Equal("GitHub API returned 404.", snapshot.Cache.Error);
        Assert.Equal(1 + GitHubReadCache.MaxConsecutiveComponentErrors * 2, client.Calls);
        Assert.DoesNotContain(client.RequestedUrls, url => url.Contains("/pulls/4/", StringComparison.Ordinal) || url.Contains("sha4", StringComparison.Ordinal));

        var duringBackoff = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(duringBackoff.Cache.Stale);
        Assert.Equal(1 + GitHubReadCache.MaxConsecutiveComponentErrors * 2, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(61));
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/1/files?per_page=100", FilesJson(["src/a.cs"]));
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/2/files?per_page=100", FilesJson(["src/b.cs"]));
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/3/files?per_page=100", FilesJson(["src/c.cs"]));
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/4/files?per_page=100", FilesJson(["src/d.cs"]));
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/5/files?per_page=100", FilesJson(["src/e.cs"]));
        var recovered = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(recovered.Cache.Stale);
        Assert.Equal(5, recovered.PathLocks.Count);
    }

    [Fact]
    public async Task GitHubCacheStopsComponentReadsOnAFatalPermissionError()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            "[" + string.Join(",", Enumerable.Range(1, 3).Select(n => PullJson(n, $"sha{n}"))) + "]");
        client.PermissionDeniedUrlContains = "/commits/sha1/check-runs";
        for (var number = 1; number <= 3; number++)
        {
            client.Enqueue($"https://api.github.com/repos/brew/topia/commits/sha{number}/check-runs?per_page=50",
                """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
            client.Enqueue($"https://api.github.com/repos/brew/topia/pulls/{number}/files?per_page=100",
                FilesJson([$"src/file-{number}.cs"]));
        }

        var cache = CreateGitHubCache(client, clock);
        var snapshot = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(snapshot.Cache.Stale);
        Assert.Equal("GitHub API returned 403.", snapshot.Cache.Error);
        Assert.Equal(2, client.Calls);
        Assert.DoesNotContain(client.RequestedUrls, url => url.Contains("/files", StringComparison.Ordinal) || url.Contains("sha2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GitHubCacheTreatsAPaginationCapHitAsIncomplete()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            $"[{PullJson(7, "abc123")}]");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        for (var page = 1; page <= GitHubReadCache.MaxFilePages; page++)
        {
            var url = page == 1
                ? "https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100"
                : $"https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100&page={page}";
            client.Enqueue(url, FilesJson(Enumerable.Range(1, 100).Select(i => $"src/p{page}-{i}.cs")));
        }

        var cache = CreateGitHubCache(client, clock);
        var snapshot = await cache.GetSnapshotAsync("brew", "topia", default);

        Assert.True(snapshot.Cache.Stale);
        Assert.Equal(GitHubReadCache.PaginationCapError, snapshot.Cache.Error);
        Assert.Equal(GitHubReadCache.MaxFilePages * GitHubReadCache.FilesPerPage, snapshot.PathLocks.Count);
    }

    [Fact]
    public async Task GitHubCacheRefusesUnapprovedRepositoriesWithoutCallingGitHub()
    {
        var client = new ScriptedGitHubClient();
        var cache = new GitHubReadCache(client, new FleetWorkerOptions(), TimeProvider.System,
            LoggerFactory.Create(_ => { }).CreateLogger<GitHubReadCache>(),
            new GitHubRepoAllowlist(new FleetWorkerOptions()));

        var denied = await Assert.ThrowsAsync<GitHubRepoNotApprovedException>(
            () => cache.GetSnapshotAsync("other", "private", default));
        Assert.Contains("server allowlist", denied.Message);
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, client.CredentialResolves);
    }

    [Fact]
    public async Task GitHubAllowlistAcceptsOnlyServerConfiguredRepositories()
    {
        using var factory = new SqliteFileTestFactory();
        await using (var db = factory.CreateDbContext())
        {
            db.Projects.Add(new Project { Name = "Named", RepositoryName = "brew/topia" });
            db.Projects.Add(new Project { Name = "Url", RepositoryUrl = "https://github.com/acme/widget.git" });
            db.Projects.Add(new Project
            {
                Name = "Sync",
                SyncProvider = ProjectSyncProvider.GitHub,
                SyncOrganization = "contoso",
                SyncProject = "board"
            });
            var feature = new Feature { Name = "Work", Project = new Project { Name = "Links" } };
            var task = new TaskItem { Name = "Linked", Feature = feature };
            db.AddRange(feature, task);
            await db.SaveChangesAsync();
            db.ExternalWorkItemLinks.Add(new ExternalWorkItemLink
            {
                TaskId = task.Id,
                Provider = ExternalProvider.GitHub,
                RepositoryExternalId = "1",
                RepositoryOwner = "linked",
                RepositoryName = "repo"
            });
            await db.SaveChangesAsync();
        }

        var options = new FleetWorkerOptions { GitHubAllowedRepositories = ["configured/repo"] };
        var allowlist = new GitHubRepoAllowlist(options);
        Assert.False(await allowlist.IsApprovedAsync("brew", "topia", default));
        Assert.False(await allowlist.IsApprovedAsync("acme", "widget", default));
        Assert.False(await allowlist.IsApprovedAsync("contoso", "board", default));
        Assert.False(await allowlist.IsApprovedAsync("linked", "repo", default));
        Assert.True(await allowlist.IsApprovedAsync("configured", "repo", default));
        Assert.False(await allowlist.IsApprovedAsync("other", "private", default));
    }

    [Fact]
    public async Task GitHubCacheResolvesTheCredentialOncePerRefreshAndStopsAtTheRequestBudget()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            $"[{PullJson(7, "abc123")}]");
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");

        var once = CreateGitHubCache(client, clock);
        var snapshot = await once.GetSnapshotAsync("brew", "topia", default);
        Assert.False(snapshot.Cache.Stale);
        Assert.Equal(3, client.Calls);
        Assert.Equal(1, client.CredentialResolves);
        Assert.Equal(0, once.RefreshGateCount);

        var budgetClient = new ScriptedGitHubClient();
        budgetClient.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50",
            $"[{PullJson(7, "abc123")}]");
        budgetClient.Enqueue("https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        budgetClient.Enqueue("https://api.github.com/repos/brew/topia/pulls/7/files?per_page=100",
            """[{"filename":"src/KanbanFlow/Program.cs"}]""");
        var budgeted = CreateGitHubCache(budgetClient, clock, new FleetWorkerOptions { GitHubMaxRequestsPerRefresh = 2 });
        var capped = await budgeted.GetSnapshotAsync("brew", "topia", default);
        Assert.True(capped.Cache.Stale);
        Assert.Equal(GitHubReadCache.RequestBudgetError, capped.Cache.Error);
        Assert.Equal(2, budgetClient.Calls);
        Assert.Equal(1, budgetClient.CredentialResolves);
    }

    [Fact]
    public async Task GitHubPullStatusFetchesOnlyTheNamedPullAndReusesTheETag()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ConditionalGitHubClient();
        client.Enqueue(
            "https://api.github.com/repos/brew/topia/pulls/12",
            PullJson(12, "abc123"),
            "\"etag-12\"");
        client.Enqueue(
            "https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""",
            "\"etag-checks\"");
        var cache = new GitHubReadCache(client, new FleetWorkerOptions { GitHubCacheTtl = TimeSpan.FromSeconds(30) }, clock,
            LoggerFactory.Create(_ => { }).CreateLogger<GitHubReadCache>(), GitHubRepoAllowlist.AllowAll);

        var first = await cache.GetPullAsync("brew", "topia", 12, default);
        Assert.Equal("open", first.State);
        Assert.Equal("pass", first.Checks);
        Assert.Equal(2, client.Calls);
        Assert.DoesNotContain(client.RequestedUrls, url => url.Contains("/pulls?", StringComparison.Ordinal));

        var cached = await cache.GetPullAsync("brew", "topia", 12, default);
        Assert.Equal(first, cached);
        Assert.Equal(2, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(31));
        var refreshed = await cache.GetPullAsync("brew", "topia", 12, default);
        Assert.Equal("open", refreshed.State);
        Assert.Equal("pass", refreshed.Checks);
        Assert.Equal(4, client.Calls);
        Assert.Equal(2, client.NotModified);
        Assert.Contains("\"etag-12\"", client.SeenETags);
        Assert.Contains("\"etag-checks\"", client.SeenETags);
    }

    [Fact]
    public async Task GitHubPullStatusesStopAtTheSharedRequestBudget()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/1", PullJson(1, "sha1"));
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/sha1/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/2", PullJson(2, "sha2"));
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/sha2/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        var cache = CreateGitHubCache(client, clock, new FleetWorkerOptions { GitHubMaxRequestsPerRefresh = 2 });

        var statuses = await cache.GetPullStatusesAsync("brew", "topia", [1, 2], default);
        Assert.True(statuses.ContainsKey(1));
        Assert.False(statuses.ContainsKey(2));
        Assert.Equal(2, client.Calls);
        Assert.DoesNotContain(client.RequestedUrls, url => url.Contains("/pulls?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GitHubPullStatusPaginatesCheckRunsPastTheFirstPage()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/12", PullJson(12, "abc123"));
        client.Enqueue(
            "https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            CheckRunsJson(50, "success"));
        client.Enqueue(
            "https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50&page=2",
            """{"check_runs":[{"name":"late-fail","status":"completed","conclusion":"failure"}]}""");
        var cache = CreateGitHubCache(client, clock);

        var status = await cache.GetPullAsync("brew", "topia", 12, default);
        Assert.Equal("fail", status.Checks);
        Assert.Contains(client.RequestedUrls, url => url.EndsWith("&page=2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GitHubPullStatusDoesNotReportPassWhenCheckPaginationHitsTheBudget()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient();
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/12", PullJson(12, "abc123"));
        client.Enqueue(
            "https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50",
            CheckRunsJson(50, "success"));
        client.Enqueue(
            "https://api.github.com/repos/brew/topia/commits/abc123/check-runs?per_page=50&page=2",
            """{"check_runs":[{"name":"late-fail","status":"completed","conclusion":"failure"}]}""");
        var cache = CreateGitHubCache(client, clock, new FleetWorkerOptions { GitHubMaxRequestsPerRefresh = 2 });

        var status = await cache.GetPullAsync("brew", "topia", 12, default);
        Assert.Null(status.Checks);
        Assert.Equal(2, client.Calls);
        Assert.DoesNotContain(client.RequestedUrls, url => url.EndsWith("&page=2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GitHubPullStatusesHonorRateLimitCooldownAndStopRequesting()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var client = new ScriptedGitHubClient
        {
            RateLimitUrlContains = "/pulls/1",
            RateLimitRetryAfter = TimeSpan.FromSeconds(40)
        };
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/2", PullJson(2, "sha2"));
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/sha2/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        var cache = CreateGitHubCache(client, clock);

        var statuses = await cache.GetPullStatusesAsync("brew", "topia", [1, 2], default);
        Assert.Empty(statuses);
        Assert.Equal(1, client.Calls);
        Assert.DoesNotContain(client.RequestedUrls, url => url.Contains("/pulls/2", StringComparison.Ordinal));

        var duringCooldown = await Assert.ThrowsAsync<GitHubReadException>(
            () => cache.GetPullAsync("brew", "topia", 2, default));
        Assert.True(duringCooldown.RateLimited);
        Assert.Equal(1, client.Calls);

        clock.Advance(TimeSpan.FromSeconds(41));
        client.RateLimitUrlContains = null;
        client.Enqueue("https://api.github.com/repos/brew/topia/pulls/1", PullJson(1, "sha1"));
        client.Enqueue("https://api.github.com/repos/brew/topia/commits/sha1/check-runs?per_page=50",
            """{"check_runs":[{"name":"verify","status":"completed","conclusion":"success"}]}""");
        var recovered = await cache.GetPullAsync("brew", "topia", 2, default);
        Assert.Equal("open", recovered.State);
        Assert.Equal("pass", recovered.Checks);
        Assert.Equal(3, client.Calls);
    }

    [Fact]
    public async Task GitHubCacheNegativeCachesFailuresAndSerializesRefreshesAcrossRepositories()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var failing = new ScriptedGitHubClient { FailNext = true };
        var cache = CreateGitHubCache(failing, clock, new FleetWorkerOptions { GitHubNegativeCacheTtl = TimeSpan.FromSeconds(15) });
        var first = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(first.Cache.Stale);
        Assert.Equal(1, failing.Calls);

        var second = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(second.Cache.Stale);
        Assert.Equal(1, failing.Calls);

        clock.Advance(TimeSpan.FromSeconds(61));
        failing.FailNext = false;
        failing.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50", "[]");
        var recovered = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(recovered.Cache.Stale);
        Assert.Equal(2, failing.Calls);

        var concurrent = new ScriptedGitHubClient { Delay = TimeSpan.FromMilliseconds(80) };
        concurrent.Enqueue("https://api.github.com/repos/brew/topia/pulls?state=open&per_page=50", "[]");
        concurrent.Enqueue("https://api.github.com/repos/brew/other/pulls?state=open&per_page=50", "[]");
        var serial = CreateGitHubCache(concurrent, clock, new FleetWorkerOptions { GitHubMaxConcurrentRefreshes = 1 });
        await Task.WhenAll(
            serial.GetSnapshotAsync("brew", "topia", default),
            serial.GetSnapshotAsync("brew", "other", default));
        Assert.Equal(1, concurrent.MaxInFlight);
        Assert.Equal(2, concurrent.Calls);
    }

    [Fact]
    public async Task LeaseReleaseDoesNotClearANewerWorkersLease()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);
        await leases.AcquireAsync(taskId, "worker-a", ["held"], default);

        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.AfterRelease = () => leases.AcquireAsync(taskId, "worker-b", ["took over"], default);
        var racing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        var released = await racing.ReleaseAsync(taskId, "worker-a", default);
        Assert.Equal("worker-b", released.ClaimedBy);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(10), released.LeaseExpiresAt);

        await using var db = factory.CreateDbContext();
        var held = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal("worker-b", held.ClaimedBy);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(10), held.LeaseExpiresAt);
    }

    [Fact]
    public async Task LeaseAcquireDoesNotWriteExpiryOntoANewerHoldersClaim()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);

        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.AfterClaim = async () =>
        {
            await tasks.ReleaseAsync(taskId, "worker-a");
            await tasks.ClaimAsync(taskId, "worker-b");
        };
        var racing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        await Assert.ThrowsAsync<TaskClaimConflictException>(() =>
            racing.AcquireAsync(taskId, "worker-a", ["held"], default));

        await using var db = factory.CreateDbContext();
        var held = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal("worker-b", held.ClaimedBy);
        Assert.Null(held.LeaseExpiresAt);
    }

    [Fact]
    public async Task LeaseHeartbeatRenewsClaimAndExpiryWithoutCallingClaimAsync()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);
        var acquired = await leases.AcquireAsync(taskId, "pc-worker", ["starting"], default);

        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.FailClaim = true;
        var renewing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        clock.Advance(TimeSpan.FromSeconds(30));
        var beat = await renewing.HeartbeatAsync(taskId, "pc-worker", ["still working"], default);
        Assert.Equal("pc-worker", beat.ClaimedBy);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, beat.ClaimedAt);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(10), beat.LeaseExpiresAt);
        Assert.NotEqual(acquired.LeaseExpiresAt, beat.LeaseExpiresAt);
        Assert.Equal("still working", beat.LastWorkerLog);

        await using var db = factory.CreateDbContext();
        var held = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal(beat.LeaseExpiresAt, held.LeaseExpiresAt);
        Assert.NotNull(held.LeaseExpiresAt);
    }

    [Fact]
    public async Task LeaseAcquireHeartbeatExpiryRetryAndBlockFollowTheTenMinuteContract()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var options = new FleetWorkerOptions { LeaseTtl = TimeSpan.FromMinutes(10), MaxStallRetries = 2 };
        var leases = new WorkerLeaseService(factory, tasks, options, clock);
        var taskId = await SeedTodoAsync(factory);

        var acquired = await leases.AcquireAsync(taskId, "pc-worker", ["starting"], default);
        Assert.Equal("pc-worker", acquired.ClaimedBy);
        Assert.Equal("InProgress", acquired.Status);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(10), acquired.LeaseExpiresAt);

        clock.Advance(TimeSpan.FromSeconds(30));
        var beat = await leases.HeartbeatAsync(taskId, "pc-worker", ["still working"], default);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(10), beat.LeaseExpiresAt);
        Assert.Contains("still working", beat.LastWorkerLog);

        await using (var auditDb = factory.CreateDbContext())
        {
            var heartbeat = await auditDb.ActivityEvents
                .Where(e => e.EntityId == taskId && e.EventType == "TaskClaimHeartbeat")
                .OrderByDescending(e => e.Id)
                .FirstAsync();
            using var before = JsonDocument.Parse(heartbeat.BeforeJson!);
            using var after = JsonDocument.Parse(heartbeat.AfterJson!);
            Assert.Equal(acquired.ClaimedAt, before.RootElement.GetProperty("claimedAt").GetDateTime());
            Assert.Equal(acquired.LeaseExpiresAt, before.RootElement.GetProperty("leaseExpiresAt").GetDateTime());
            Assert.False(before.RootElement.TryGetProperty("lastWorkerLog", out _));
            Assert.True(before.RootElement.GetProperty("hasLastWorkerLog").GetBoolean());
            Assert.Equal(1, before.RootElement.GetProperty("lastWorkerLogLineCount").GetInt32());
            Assert.Equal(beat.ClaimedAt, after.RootElement.GetProperty("claimedAt").GetDateTime());
            Assert.Equal(beat.LeaseExpiresAt, after.RootElement.GetProperty("leaseExpiresAt").GetDateTime());
            Assert.False(after.RootElement.TryGetProperty("lastWorkerLog", out _));
            Assert.True(after.RootElement.GetProperty("hasLastWorkerLog").GetBoolean());
            Assert.Equal(1, after.RootElement.GetProperty("lastWorkerLogLineCount").GetInt32());
            Assert.Equal(
                TaskService.ComputeLastWorkerLogSha256(beat.LastWorkerLog),
                after.RootElement.GetProperty("lastWorkerLogSha256").GetString());
        }

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, await leases.SweepExpiredAsync(default));
        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Null(task.ClaimedBy);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.Equal(1, task.StallRetryCount);
            Assert.False(task.WorkerBlocked);
        }

        await leases.AcquireAsync(taskId, "pc-worker", ["retry-1"], default);
        clock.Advance(TimeSpan.FromMinutes(11));
        await leases.SweepExpiredAsync(default);
        await leases.AcquireAsync(taskId, "pc-worker", ["retry-2"], default);
        clock.Advance(TimeSpan.FromMinutes(11));
        await leases.SweepExpiredAsync(default);

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.Include(t => t.Comments).SingleAsync(t => t.Id == taskId);
            Assert.Equal(3, task.StallRetryCount);
            Assert.True(task.WorkerBlocked);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.Contains(task.Comments, c => c.Type == CommentType.Blocked && c.Text.Contains("retry-2"));
            Assert.True(TaskFilter.HasIncompleteBlockers(task));
        }
    }

    [Fact]
    public async Task BlockedCommentKeepsFullLastThirtyLogLines()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions { MaxStallRetries = 2 }, clock);
        var taskId = await SeedTodoAsync(factory);
        var longLine = new string('x', 500) + "-diagnostic-tail";
        var lines = Enumerable.Range(1, 30).Select(i => i == 30 ? longLine : $"line-{i}-" + new string('y', 300)).ToArray();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await leases.AcquireAsync(taskId, "pc-worker", lines, default);
            clock.Advance(TimeSpan.FromMinutes(11));
            await leases.SweepExpiredAsync(default);
        }

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.Include(t => t.Comments).SingleAsync(t => t.Id == taskId);
        Assert.True(task.WorkerBlocked);
        Assert.Contains(longLine, task.LastWorkerLog);
        Assert.True(task.LastWorkerLog!.Length > 8000);
        Assert.Contains(task.Comments, c => c.Type == CommentType.Blocked && c.Text.Contains(longLine) && c.Text.Contains(task.LastWorkerLog));
    }

    [Fact]
    public async Task LeaseFailureKeepsTheFullLastThirtyLinesWithoutTruncation()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);
        await leases.AcquireAsync(taskId, "pc-worker", ["starting"], default);

        var lines = Enumerable.Range(1, 40)
            .Select(i => $"line-{i}-" + new string('z', 800) + $"-tail-{i}")
            .ToArray();
        var failed = await leases.FailAsync(taskId, "pc-worker", lines, default);
        var expected = string.Join('\n', lines.TakeLast(30));

        Assert.Equal(expected, failed.LastWorkerLog);
        Assert.True(Encoding.UTF8.GetByteCount(failed.LastWorkerLog!) > 16 * 1024);
        Assert.DoesNotContain("line-1-", failed.LastWorkerLog);
        Assert.DoesNotContain("line-10-", failed.LastWorkerLog);
        Assert.Contains("line-11-", failed.LastWorkerLog);
        Assert.Contains("line-40-", failed.LastWorkerLog);
        Assert.Contains("-tail-40", failed.LastWorkerLog);
        Assert.Equal(30, failed.LastWorkerLog!.Split('\n').Length);

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal(expected, task.LastWorkerLog);

        var failureAudit = await db.ActivityEvents
            .Where(e => e.TaskId == taskId && e.EventType == "TaskUpdated")
            .OrderByDescending(e => e.Id)
            .FirstAsync();
        Assert.DoesNotContain("line-40-", failureAudit.AfterJson ?? "");
        using var after = JsonDocument.Parse(failureAudit.AfterJson!);
        Assert.False(after.RootElement.TryGetProperty("lastWorkerLog", out _));
        Assert.Equal(
            TaskService.ComputeLastWorkerLogSha256(expected),
            after.RootElement.GetProperty("lastWorkerLogSha256").GetString());
    }

    [Fact]
    public async Task TaskActivitySnapshotDoesNotCopyLastWorkerLogIntoClaimAudits()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);
        await leases.AcquireAsync(taskId, "pc-worker", ["starting"], default);

        const string marker = "SECRET-WORKER-LOG-BODY";
        var bulky = marker + "-" + new string('q', 4000);
        await leases.FailAsync(taskId, "pc-worker", [bulky], default);
        clock.Advance(TimeSpan.FromSeconds(5));
        await tasks.ClaimAsync(taskId, "pc-worker", default);

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Contains(marker, task.LastWorkerLog);

        var events = await db.ActivityEvents.Where(e => e.TaskId == taskId).ToListAsync();
        Assert.NotEmpty(events);
        Assert.All(events, e =>
        {
            Assert.DoesNotContain(marker, e.BeforeJson ?? "");
            Assert.DoesNotContain(marker, e.AfterJson ?? "");
        });

        var claimAudit = events
            .Where(e => e.EventType is "TaskClaimed" or "TaskClaimRenewed" or "TaskClaimHeartbeat")
            .OrderByDescending(e => e.Id)
            .First();
        using var before = JsonDocument.Parse(claimAudit.BeforeJson!);
        using var after = JsonDocument.Parse(claimAudit.AfterJson!);
        Assert.False(before.RootElement.TryGetProperty("lastWorkerLog", out _));
        Assert.False(after.RootElement.TryGetProperty("lastWorkerLog", out _));
        Assert.True(after.RootElement.GetProperty("hasLastWorkerLog").GetBoolean());
        Assert.Equal(1, after.RootElement.GetProperty("lastWorkerLogLineCount").GetInt32());
        Assert.Equal(
            TaskService.ComputeLastWorkerLogSha256(task.LastWorkerLog),
            after.RootElement.GetProperty("lastWorkerLogSha256").GetString());
    }

    [Fact]
    public async Task UnblockClearsWorkerBlockedAndAllowsANewLease()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions { MaxStallRetries = 2 }, clock);
        var taskId = await SeedTodoAsync(factory);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await leases.AcquireAsync(taskId, "pc-worker", ["stall"], default);
            clock.Advance(TimeSpan.FromMinutes(11));
            await leases.SweepExpiredAsync(default);
        }

        await Assert.ThrowsAsync<ValidationException>(() => leases.AcquireAsync(taskId, "pc-worker", ["again"], default));
        var cleared = await leases.UnblockAsync(taskId, "operator", default);
        Assert.False(cleared.WorkerBlocked);
        Assert.Equal(0, cleared.StallRetryCount);

        var acquired = await leases.AcquireAsync(taskId, "pc-worker", ["resumed"], default);
        Assert.Equal("InProgress", acquired.Status);
        Assert.False(acquired.WorkerBlocked);

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.Include(t => t.Comments).SingleAsync(t => t.Id == taskId);
        Assert.Contains(task.Comments, c => c.Type == CommentType.Note && c.Text.Contains("Worker block cleared by operator"));
    }

    [Fact]
    public async Task OrdinaryReleaseAndClaimClearLeaseExpiresAtSoTheSweeperLeavesALaterClaimAlone()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);

        await leases.AcquireAsync(taskId, "pc-worker", ["leased"], default);
        await tasks.ReleaseAsync(taskId, "pc-worker");
        await using (var db = factory.CreateDbContext())
        {
            var released = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Null(released.ClaimedBy);
            Assert.Null(released.LeaseExpiresAt);
        }

        await tasks.ClaimAsync(taskId, "desk-agent");
        await using (var db = factory.CreateDbContext())
        {
            var claimed = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal("desk-agent", claimed.ClaimedBy);
            Assert.Null(claimed.LeaseExpiresAt);
        }

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(0, await leases.SweepExpiredAsync(default));
        await using (var db = factory.CreateDbContext())
        {
            var held = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal("desk-agent", held.ClaimedBy);
            Assert.Equal(WorkStatus.InProgress, held.Status);
            Assert.Null(held.LeaseExpiresAt);
        }
    }

    [Fact]
    public async Task OrdinaryClaimRenewalAuditsClearingAnExistingWorkerLease()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);

        var acquired = await leases.AcquireAsync(taskId, "pc-worker", ["leased"], default);
        Assert.NotNull(acquired.LeaseExpiresAt);

        var renewed = await tasks.ClaimAsync(taskId, "pc-worker");
        Assert.Null(renewed.LeaseExpiresAt);

        await using var db = factory.CreateDbContext();
        var heartbeat = await db.ActivityEvents
            .Where(e => e.EntityId == taskId && e.EventType == "TaskClaimHeartbeat")
            .OrderByDescending(e => e.Id)
            .FirstAsync();
        using var before = JsonDocument.Parse(heartbeat.BeforeJson!);
        using var after = JsonDocument.Parse(heartbeat.AfterJson!);
        Assert.Equal(acquired.LeaseExpiresAt, before.RootElement.GetProperty("leaseExpiresAt").GetDateTime());
        Assert.Equal(JsonValueKind.Null, after.RootElement.GetProperty("leaseExpiresAt").ValueKind);
    }

    [Fact]
    public async Task CancelledAcquireRollsBackTheCommittedClaim()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var taskId = await SeedTodoAsync(factory);

        using var cts = new CancellationTokenSource();
        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.AfterClaim = () =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };
        var racing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => racing.AcquireAsync(taskId, "pc-worker", ["leased"], cts.Token));

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Null(task.ClaimedBy);
        Assert.Null(task.ClaimedAt);
        Assert.Null(task.LeaseExpiresAt);
        Assert.Equal(WorkStatus.Todo, task.Status);
        Assert.Null(task.Assignee);
    }

    [Fact]
    public async Task CancelledTakeoverRestoresThePreviousStaleClaim()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var taskId = await SeedTodoAsync(factory);

        var original = await tasks.ClaimAsync(taskId, "worker-a");
        var originalClaimedAt = original.ClaimedAt;
        Assert.Equal("worker-a", original.ClaimedBy);
        Assert.Null(original.LeaseExpiresAt);

        clock.Advance(TimeSpan.FromHours(25));
        using var cts = new CancellationTokenSource();
        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.AfterClaim = () =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };
        var racing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => racing.AcquireAsync(taskId, "worker-b", ["takeover"], cts.Token));

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal("worker-a", task.ClaimedBy);
        Assert.Equal(originalClaimedAt, task.ClaimedAt);
        Assert.Null(task.LeaseExpiresAt);
        Assert.Equal(WorkStatus.Todo, task.Status);
    }

    [Theory]
    [InlineData(WorkStatus.Review)]
    [InlineData(WorkStatus.Done)]
    public async Task AcquireDoesNotReopenACardMovedAfterTheClaim(WorkStatus movedTo)
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var taskId = await SeedTodoAsync(factory);

        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.AfterClaim = () => tasks.ChangeStatusAsync(taskId, movedTo, "operator");
        var racing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        var error = await Assert.ThrowsAsync<ValidationException>(
            () => racing.AcquireAsync(taskId, "pc-worker", ["leased"], default));
        Assert.Contains("Ready or Todo", error.Message);

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal(movedTo, task.Status);
        Assert.Null(task.ClaimedBy);
        Assert.Null(task.ClaimedAt);
        Assert.Null(task.LeaseExpiresAt);
    }

    [Fact]
    public async Task AcquireRollbackLeavesAnOperatorStartInPlace()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var taskId = await SeedTodoAsync(factory);

        using var cts = new CancellationTokenSource();
        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.AfterClaim = async () =>
        {
            await tasks.ChangeStatusAsync(taskId, WorkStatus.InProgress, "operator");
            cts.Cancel();
        };
        var racing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => racing.AcquireAsync(taskId, "pc-worker", ["leased"], cts.Token));

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal(WorkStatus.InProgress, task.Status);
        Assert.Null(task.ClaimedBy);
        Assert.Null(task.ClaimedAt);
        Assert.Null(task.LeaseExpiresAt);
    }

    [Fact]
    public async Task AcquireRollbackLeavesAnOperatorAssigneeChangeInPlace()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var taskId = await SeedTodoAsync(factory);
        await tasks.AssignAsync(taskId, "alice", "operator", claim: false, startWork: false);

        using var cts = new CancellationTokenSource();
        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.AfterClaim = async () =>
        {
            await tasks.AssignAsync(taskId, "bob", "operator", claim: false, startWork: false);
            cts.Cancel();
        };
        var racing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => racing.AcquireAsync(taskId, "pc-worker", ["leased"], cts.Token));

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal("bob", task.Assignee);
        Assert.Equal(WorkStatus.Todo, task.Status);
        Assert.Null(task.ClaimedBy);
        Assert.Null(task.ClaimedAt);
        Assert.Null(task.LeaseExpiresAt);
    }

    [Fact]
    public async Task LateFailureReportDoesNotOverwriteANewerHoldersWorkerLog()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);

        await leases.AcquireAsync(taskId, "worker-a", ["a-start"], default);
        await leases.ReleaseAsync(taskId, "worker-a", default);
        await leases.AcquireAsync(taskId, "worker-b", ["b-log"], default);

        var error = await Assert.ThrowsAsync<TaskClaimConflictException>(
            () => leases.FailAsync(taskId, "worker-a", ["a-late-failure"], default));
        Assert.Contains("worker-b", error.Message);

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal("worker-b", task.ClaimedBy);
        Assert.Equal("b-log", task.LastWorkerLog);
    }

    [Fact]
    public async Task ConcurrentLateFailureDoesNotOverwriteANewerHoldersWorkerLog()
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            using var factory = new SqliteFileTestFactory();
            var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
            var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
            var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
            var taskId = await SeedTodoAsync(factory);
            await leases.AcquireAsync(taskId, "worker-a", ["a-start"], default);

            var fail = Task.Run(async () =>
            {
                try { await leases.FailAsync(taskId, "worker-a", ["a-late-failure"], default); }
                catch (TaskClaimConflictException) { /* B already holds the card */ }
            });
            var takeover = Task.Run(async () =>
            {
                try { await leases.ReleaseAsync(taskId, "worker-a", default); }
                catch (Exception) { /* failure report may already have left the claim in place */ }
                try { await leases.AcquireAsync(taskId, "worker-b", ["b-log"], default); }
                catch (TaskClaimConflictException) { /* A still holds the card */ }
            });
            await Task.WhenAll(fail, takeover);

            await using var db = factory.CreateDbContext();
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            if (ClaimPolicy.IsSameActor(task.ClaimedBy, "worker-b"))
                Assert.Equal("b-log", task.LastWorkerLog);
        }
    }

    [Fact]
    public async Task LateAcquireFailureDoesNotUndoANewerLeaseByTheSameActor()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var taskId = await SeedTodoAsync(factory);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);

        var startedSecond = false;
        var proxy = DispatchProxy.Create<ITaskService, ReleaseThenClaimProxy>();
        var interceptor = (ReleaseThenClaimProxy)(object)proxy;
        interceptor.Inner = tasks;
        interceptor.AfterClaim = async () =>
        {
            if (startedSecond) return;
            startedSecond = true;
            clock.Advance(TimeSpan.FromSeconds(1));
            await leases.AcquireAsync(taskId, "pc-worker", ["second"], default);
            throw new InvalidOperationException("late first acquire failure");
        };
        var racing = new WorkerLeaseService(factory, proxy, new FleetWorkerOptions(), clock);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => racing.AcquireAsync(taskId, "pc-worker", ["first"], default));
        Assert.Equal("late first acquire failure", error.Message);

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal("pc-worker", task.ClaimedBy);
        Assert.Equal(WorkStatus.InProgress, task.Status);
        Assert.Equal(clock.GetUtcNow().UtcDateTime.AddMinutes(10), task.LeaseExpiresAt);
        Assert.Equal("second", task.LastWorkerLog);
    }

    [Fact]
    public async Task LeavingInProgressClearsTheWorkerLeaseSoFinishedWorkIsNotAStall()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions { MaxStallRetries = 2 }, clock);
        var reviewId = await SeedTodoAsync(factory);
        var doneId = await SeedTodoAsync(factory);

        await leases.AcquireAsync(reviewId, "pc-worker", ["review"], default);
        await leases.AcquireAsync(doneId, "pc-worker", ["done"], default);
        await tasks.ChangeStatusAsync(reviewId, WorkStatus.Review, "pc-worker");
        await tasks.ChangeStatusAsync(doneId, WorkStatus.Done, "pc-worker");

        await using (var db = factory.CreateDbContext())
        {
            var review = await db.Tasks.SingleAsync(t => t.Id == reviewId);
            var done = await db.Tasks.SingleAsync(t => t.Id == doneId);
            Assert.Equal(WorkStatus.Review, review.Status);
            Assert.Equal(WorkStatus.Done, done.Status);
            Assert.Equal("pc-worker", review.ClaimedBy);
            Assert.Equal("pc-worker", done.ClaimedBy);
            Assert.Null(review.LeaseExpiresAt);
            Assert.Null(done.LeaseExpiresAt);
        }

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(0, await leases.SweepExpiredAsync(default));
        await using (var db = factory.CreateDbContext())
        {
            var review = await db.Tasks.Include(t => t.Comments).SingleAsync(t => t.Id == reviewId);
            var done = await db.Tasks.Include(t => t.Comments).SingleAsync(t => t.Id == doneId);
            Assert.Equal(WorkStatus.Review, review.Status);
            Assert.Equal(WorkStatus.Done, done.Status);
            Assert.Equal(0, review.StallRetryCount);
            Assert.Equal(0, done.StallRetryCount);
            Assert.False(review.WorkerBlocked);
            Assert.False(done.WorkerBlocked);
            Assert.DoesNotContain(review.Comments, c => c.Type == CommentType.Blocked);
            Assert.DoesNotContain(done.Comments, c => c.Type == CommentType.Blocked);
        }
    }

    [Fact]
    public async Task ExpiredLeaseOnANonInProgressCardClearsExpiryWithoutCountingAStall()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions { MaxStallRetries = 2 }, clock);
        var taskId = await SeedTodoAsync(factory);

        await leases.AcquireAsync(taskId, "pc-worker", ["leased"], default);
        await using (var db = factory.CreateDbContext())
        {
            var leftover = await db.Tasks.SingleAsync(t => t.Id == taskId);
            leftover.Status = WorkStatus.Review;
            leftover.StallRetryCount = 2;
            await db.SaveChangesAsync();
        }

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, await leases.SweepExpiredAsync(default));
        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.Include(t => t.Comments).SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Review, task.Status);
            Assert.Equal("pc-worker", task.ClaimedBy);
            Assert.Null(task.LeaseExpiresAt);
            Assert.Equal(2, task.StallRetryCount);
            Assert.False(task.WorkerBlocked);
            Assert.DoesNotContain(task.Comments, c => c.Type == CommentType.Blocked);
        }
    }

    [Fact]
    public async Task ExpiredLeaseRecoveryLeavesANewerClaimAndInProgressCardAlone()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        var taskId = await SeedTodoAsync(factory);

        await leases.AcquireAsync(taskId, "pc-worker", ["leased"], default);
        clock.Advance(TimeSpan.FromMinutes(11));
        await tasks.ReleaseAsync(taskId, "pc-worker");
        await tasks.ClaimAsync(taskId, "new-holder");
        await tasks.ChangeStatusAsync(taskId, WorkStatus.InProgress, "new-holder");

        Assert.Equal(0, await leases.SweepExpiredAsync(default));
        await using var db = factory.CreateDbContext();
        var held = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal("new-holder", held.ClaimedBy);
        Assert.Equal(WorkStatus.InProgress, held.Status);
        Assert.Null(held.LeaseExpiresAt);
        Assert.Equal(0, held.StallRetryCount);
    }

    [Fact]
    public async Task ConcurrentReleaseAndClaimDuringExpirySweepKeepsTheNewHolder()
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            using var factory = new SqliteFileTestFactory();
            var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
            var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
            var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
            var taskId = await SeedTodoAsync(factory);

            await leases.AcquireAsync(taskId, "pc-worker", ["leased"], default);
            clock.Advance(TimeSpan.FromMinutes(11));

            var sweep = leases.SweepExpiredAsync(default);
            var reclaim = Task.Run(async () =>
            {
                try { await tasks.ReleaseAsync(taskId, "pc-worker"); }
                catch (Exception) { /* sweeper may already have cleared the expired holder */ }
                await tasks.ClaimAsync(taskId, "new-holder");
                await using var db = factory.CreateDbContext();
                var status = await db.Tasks.Where(t => t.Id == taskId).Select(t => t.Status).SingleAsync();
                if (status != WorkStatus.InProgress)
                    await tasks.ChangeStatusAsync(taskId, WorkStatus.InProgress, "new-holder");
            });
            await Task.WhenAll(sweep, reclaim);

            await using (var db = factory.CreateDbContext())
            {
                var held = await db.Tasks.SingleAsync(t => t.Id == taskId);
                Assert.Equal("new-holder", held.ClaimedBy);
                Assert.Equal(WorkStatus.InProgress, held.Status);
                Assert.Null(held.LeaseExpiresAt);
            }
        }
    }

    [Fact]
    public async Task LeaseAcquireRejectsUnreadyCardsBeforeCommittingAClaim()
    {
        using var factory = new SqliteFileTestFactory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T01:00:00Z"));
        var tasks = new TaskService(factory, clock: () => clock.GetUtcNow().UtcDateTime);
        var leases = new WorkerLeaseService(factory, tasks, new FleetWorkerOptions(), clock);
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Ready gate", ReadinessPolicy = ReadinessPolicy.Enforce };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem { Name = "Unready card", Status = WorkStatus.Todo, Feature = feature };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            taskId = task.Id;
        }

        await Assert.ThrowsAsync<DefinitionOfReadyNotMetException>(() =>
            leases.AcquireAsync(taskId, "pc-worker", ["nope"], default));

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.Null(task.ClaimedBy);
            Assert.Null(task.ClaimedAt);
            Assert.Null(task.LeaseExpiresAt);
            Assert.Null(task.Assignee);
        }
    }

    [Fact]
    public void SchemaPatcherAddsHeartbeatTableAndLeaseColumnsIdempotently()
    {
        using var factory = new SqliteFileTestFactory();
        using var db = factory.CreateDbContext();
        FleetWorkerSchema.EnsureSchema(db);
        FleetWorkerSchema.EnsureSchema(db);
        db.Database.OpenConnection();
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'FleetPcHeartbeats'";
        Assert.Equal(1, Convert.ToInt32(command.ExecuteScalar()));
        command.CommandText = "PRAGMA table_info('Tasks')";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = command.ExecuteReader())
            while (reader.Read()) columns.Add(reader.GetString(1));
        Assert.Contains("LeaseExpiresAt", columns);
        Assert.Contains("StallRetryCount", columns);
        Assert.Contains("WorkerBlocked", columns);
        Assert.Contains("LastWorkerLog", columns);
    }

    [Fact]
    public async Task HeartbeatAndLeaseEndpointsRoundTripOnALiveHost()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedTodoAsync(factory);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var heartbeat = await client.PostAsJsonAsync("/api/fleet/heartbeat", new
        {
            machineName = "Dell",
            cpuPercent = 22.5,
            freeRamGiB = 11.2,
            freeDiskGiB = 40,
            claudeProcesses = 1,
            codexProcesses = 0,
            worktreeBranch = "feat/heartbeat",
            snapshot = new
            {
                sampledAt = DateTimeOffset.UtcNow, cpuPercent = 42, ramUsedBytes = 50, ramTotalBytes = 100,
                disks = Array.Empty<object>(), lanes = new[] { new { laneId = "A", agentProcesses = 1 } }
            },
            cardId = taskId,
            actor = "dell-worker"
        });
        Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
        await using (var telemetry = factory.CreateDbContext())
        {
            Assert.NotNull((await telemetry.FleetPcHeartbeats.SingleAsync()).SnapshotJson);
            Assert.Equal(42, (await telemetry.FleetPcSamples.SingleAsync()).Cpu);
        }

        var lease = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease", new { actor = "dell-worker", logLines = new[] { "claimed" } });
        Assert.Equal(HttpStatusCode.OK, lease.StatusCode);
        using var leaseDoc = JsonDocument.Parse(await lease.Content.ReadAsStringAsync());
        Assert.Equal("dell-worker", leaseDoc.RootElement.GetProperty("claimedBy").GetString());

        var renew = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease/heartbeat", new { actor = "dell-worker", logLines = new[] { "line-1", "line-2" } });
        Assert.Equal(HttpStatusCode.OK, renew.StatusCode);

        var live = await client.GetAsync("/api/fleet/heartbeats?projectId=1");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        var body = await live.Content.ReadAsStringAsync();
        Assert.Contains("Dell", body);
        Assert.DoesNotContain("ghp_", body);

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            task.WorkerBlocked = true;
            task.StallRetryCount = 3;
            await db.SaveChangesAsync();
        }

        var unblock = await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease/unblock", new { actor = "operator" });
        Assert.Equal(HttpStatusCode.OK, unblock.StatusCode);
        using var unblockDoc = JsonDocument.Parse(await unblock.Content.ReadAsStringAsync());
        Assert.False(unblockDoc.RootElement.GetProperty("workerBlocked").GetBoolean());
        Assert.Equal(0, unblockDoc.RootElement.GetProperty("stallRetryCount").GetInt32());
    }

    [Fact]
    public async Task CombinedLeasePostsAcceptWorkerActorAndLaneMachineBodies()
    {
        using var factory = new SqliteFileTestFactory();
        var workerTaskId = await SeedTodoAsync(factory);
        int laneTaskId;
        await using (var db = factory.CreateDbContext())
        {
            var feature = new Feature { Name = "Lanes", Project = new Project { Name = "Fleet lanes" } };
            var task = new TaskItem { Name = "Lane card", Status = WorkStatus.Todo, Feature = feature };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            laneTaskId = task.Id;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddSingleton<AzureVmDiscovery>();
        builder.Services.AddSingleton<FleetLiveComposer>();
        builder.Services.AddSingleton<IGitHubReadClient, GitHubHttpReadClient>();
        builder.Services.AddSingleton<IGitHubRepoAllowlist, GitHubRepoAllowlist>();
        builder.Services.AddSingleton<GitHubReadCache>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-lease-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        builder.Services.AddSingleton(new TaskAttachmentStorage(attachments));
        builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<WorkerLeaseService>();
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetProjectMemoryStore>();
        builder.Services.AddScoped<FleetHandoffStore>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetLiveService>();
        builder.Services.AddLogging();
        await using var app = builder.Build();
        app.MapFleetEndpoints();
        app.MapFleetWorkerEndpoints(mapWorkerLeaseAcquireAndHeartbeat: false);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var workerLease = await client.PostAsJsonAsync($"/api/tasks/{workerTaskId}/lease", new { actor = "dell-worker", logLines = new[] { "claimed" } });
        Assert.Equal(HttpStatusCode.OK, workerLease.StatusCode);
        using var workerDoc = JsonDocument.Parse(await workerLease.Content.ReadAsStringAsync());
        Assert.Equal("dell-worker", workerDoc.RootElement.GetProperty("claimedBy").GetString());

        var workerRenew = await client.PostAsJsonAsync($"/api/tasks/{workerTaskId}/lease/heartbeat", new { actor = "dell-worker" });
        Assert.Equal(HttpStatusCode.OK, workerRenew.StatusCode);

        var laneLease = await client.PostAsJsonAsync($"/api/tasks/{laneTaskId}/lease", new
        {
            machineId = "pc:Birch",
            laneId = "claude-1",
            provider = "Claude",
            ttlSeconds = 30
        });
        Assert.Equal(HttpStatusCode.OK, laneLease.StatusCode);
        using var laneDoc = JsonDocument.Parse(await laneLease.Content.ReadAsStringAsync());
        Assert.Equal("pc:Birch", laneDoc.RootElement.GetProperty("machineId").GetString());

        var laneRenew = await client.PostAsJsonAsync($"/api/tasks/{laneTaskId}/lease/heartbeat", new
        {
            machineId = "pc:Birch",
            laneId = "claude-1"
        });
        Assert.Equal(HttpStatusCode.OK, laneRenew.StatusCode);
    }

    [Fact]
    public async Task GitHubReadRoutesReturnForbiddenForRepositoriesThatAreNotConfigured()
    {
        using var factory = new SqliteFileTestFactory();
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        foreach (var path in new[]
                 {
                     "/api/github/other/private/reads",
                     "/api/github/other/private/pulls",
                     "/api/github/other/private/checks",
                     "/api/github/other/private/path-locks"
                 })
        {
            var denied = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var body = await denied.Content.ReadAsStringAsync();
            Assert.Contains("server allowlist", body);
            Assert.DoesNotContain("token", body, StringComparison.OrdinalIgnoreCase);
        }

        await using (var db = factory.CreateDbContext())
        {
            db.Projects.Add(new Project { Name = "Caller bound", RepositoryName = "brew/topia" });
            await db.SaveChangesAsync();
        }

        var stillDenied = await client.GetAsync("/api/github/brew/topia/reads");
        Assert.Equal(HttpStatusCode.Forbidden, stillDenied.StatusCode);

        await using var allowedApp = await StartAsync(factory, new FleetWorkerOptions
        {
            AzureVmDiscoveryEnabled = false,
            LeaseSweeperEnabled = false,
            GitHubAllowedRepositories = ["brew/topia"]
        });
        using var allowedClient = new HttpClient { BaseAddress = new Uri(allowedApp.Urls.Single()) };
        var allowed = await allowedClient.GetAsync("/api/github/brew/topia/reads");
        Assert.NotEqual(HttpStatusCode.Forbidden, allowed.StatusCode);
    }

    private static string PullJson(int number, string? sha)
    {
        var head = sha is null
            ? $"{{\"ref\":\"feat/{number}\"}}"
            : $"{{\"ref\":\"feat/{number}\",\"sha\":\"{sha}\"}}";
        return $"{{\"number\":{number},\"title\":\"PR {number}\",\"html_url\":\"https://github.com/brew/topia/pull/{number}\",\"draft\":false,\"head\":{head},\"user\":{{\"login\":\"joel\"}}}}";
    }

    private static string CheckRunsJson(IEnumerable<string> names) =>
        "{\"check_runs\":[" + string.Join(",", names.Select(name => $"{{\"name\":\"{name}\",\"status\":\"completed\",\"conclusion\":\"success\"}}")) + "]}";

    private static string CheckRunsJson(int count, string conclusion) =>
        "{\"check_runs\":[" + string.Join(",", Enumerable.Range(1, count).Select(i =>
            $"{{\"name\":\"check-{i}\",\"status\":\"completed\",\"conclusion\":\"{conclusion}\"}}")) + "]}";

    private static string FilesJson(IEnumerable<string> paths) =>
        "[" + string.Join(",", paths.Select(path => $"{{\"filename\":\"{path}\"}}")) + "]";

    private static async Task<int> SeedTodoAsync(SqliteFileTestFactory factory)
    {
        await using var db = factory.CreateDbContext();
        var project = new Project { Name = "Fleet workers" };
        var feature = new Feature { Name = "Work", Project = project };
        var task = new TaskItem { Name = "Ready card", Status = WorkStatus.Todo, Feature = feature };
        db.AddRange(project, feature, task);
        await db.SaveChangesAsync();
        return task.Id;
    }

    private static async Task<WebApplication> StartAsync(SqliteFileTestFactory factory, FleetWorkerOptions? fleetOptions = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(fleetOptions ?? new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddSingleton<AzureVmDiscovery>();
        builder.Services.AddSingleton<FleetLiveComposer>();
        builder.Services.AddSingleton<IGitHubReadClient, GitHubHttpReadClient>();
        builder.Services.AddSingleton<IGitHubRepoAllowlist, GitHubRepoAllowlist>();
        builder.Services.AddSingleton<GitHubReadCache>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<WorkerLeaseService>();
        builder.Services.AddLogging();
        var app = builder.Build();
        app.MapFleetEndpoints();
        app.MapFleetWorkerEndpoints(mapWorkerLeaseAcquireAndHeartbeat: false);
        await app.StartAsync();
        return app;
    }

    private static GitHubReadCache CreateGitHubCache(
        ScriptedGitHubClient client,
        TimeProvider clock,
        FleetWorkerOptions? options = null) =>
        new(client, options ?? new FleetWorkerOptions(), clock,
            LoggerFactory.Create(_ => { }).CreateLogger<GitHubReadCache>(),
            GitHubRepoAllowlist.AllowAll);

    private sealed class ConditionalGitHubClient : IGitHubReadClient
    {
        private readonly Dictionary<string, (string Body, string ETag)> responses = new(StringComparer.Ordinal);
        private readonly List<string> requestedUrls = [];
        private readonly List<string> seenETags = [];
        private int calls;
        private int notModified;
        public int Calls => calls;
        public int NotModified => notModified;
        public IReadOnlyList<string> RequestedUrls => requestedUrls;
        public IReadOnlyList<string> SeenETags => seenETags;

        public void Enqueue(string url, string body, string etag) => responses[url] = (body, etag);

        public Task<string?> ResolveCredentialAsync(CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<string> GetAsync(string url, string? credential, CancellationToken ct) =>
            Task.FromResult(responses[url].Body);

        public Task<GitHubReadResponse> GetConditionalAsync(
            string url, string? credential, string? etag, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            requestedUrls.Add(url);
            if (!string.IsNullOrWhiteSpace(etag))
                seenETags.Add(etag);
            var stored = responses[url];
            if (!string.IsNullOrWhiteSpace(etag) && string.Equals(etag, stored.ETag, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref notModified);
                return Task.FromResult(new GitHubReadResponse("", stored.ETag, true));
            }
            return Task.FromResult(new GitHubReadResponse(stored.Body, stored.ETag, false));
        }
    }

    private sealed class ScriptedGitHubClient : IGitHubReadClient
    {
        private readonly Dictionary<string, string> responses = new(StringComparer.Ordinal);
        private readonly List<string> requestedUrls = [];
        private int calls;
        private int credentialResolves;
        private int inFlight;
        private int maxInFlight;
        public int Calls => calls;
        public int CredentialResolves => credentialResolves;
        public int MaxInFlight => maxInFlight;
        public IReadOnlyList<string> RequestedUrls => requestedUrls;
        public bool FailNext { get; set; }
        public TimeSpan? RateLimitNext { get; set; }
        public string? RateLimitUrlContains { get; set; }
        public int RateLimitStatusCode { get; set; } = 429;
        public TimeSpan? RateLimitRetryAfter { get; set; } = TimeSpan.FromSeconds(40);
        public string? FailUrlContains { get; set; }
        public string? PermissionDeniedUrlContains { get; set; }
        public TimeSpan Delay { get; set; }
        public Action? BeforeGet { get; set; }

        public void Enqueue(string url, string body) => responses[url] = body;

        public Task<string?> ResolveCredentialAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref credentialResolves);
            return Task.FromResult<string?>(null);
        }

        public async Task<string> GetAsync(string url, string? credential, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            lock (requestedUrls) requestedUrls.Add(url);
            var current = Interlocked.Increment(ref inFlight);
            int snapshot;
            while (current > (snapshot = maxInFlight))
                Interlocked.CompareExchange(ref maxInFlight, current, snapshot);
            try
            {
                if (Delay > TimeSpan.Zero)
                    await Task.Delay(Delay, ct);
                BeforeGet?.Invoke();
                if (RateLimitNext is TimeSpan retryAfter)
                {
                    RateLimitNext = null;
                    throw new GitHubReadException("GitHub rate limit or permission error.", 429, retryAfter);
                }
                if (RateLimitUrlContains is string limited && url.Contains(limited, StringComparison.Ordinal))
                    throw new GitHubReadException("GitHub rate limit or permission error.", RateLimitStatusCode, RateLimitRetryAfter, rateLimited: true);
                if (FailNext || (FailUrlContains is string fragment && url.Contains(fragment, StringComparison.Ordinal)))
                    throw new HttpRequestException("network down");
                if (PermissionDeniedUrlContains is string denied && url.Contains(denied, StringComparison.Ordinal))
                    throw new GitHubReadException("GitHub API returned 403.", 403);
                if (!responses.TryGetValue(url, out var body))
                    throw new GitHubReadException("GitHub API returned 404.", 404);
                return body;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }
    }

    public class ReleaseThenClaimProxy : DispatchProxy
    {
        public ITaskService Inner { get; set; } = null!;
        public Func<Task>? AfterRelease { get; set; }
        public Func<Task>? AfterClaim { get; set; }
        public bool FailClaim { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (FailClaim && targetMethod!.Name == nameof(ITaskService.ClaimAsync))
                throw new InvalidOperationException("Heartbeat must not call ClaimAsync.");
            var result = targetMethod!.Invoke(Inner, args);
            if (targetMethod.Name == nameof(ITaskService.ReleaseAsync) && result is Task<TaskItem> released)
                return ContinueAfterRelease(released);
            if (targetMethod.Name == nameof(ITaskService.ClaimAsync) && result is Task<TaskItem> claimed)
                return ContinueAfterClaim(claimed);
            return result;
        }

        private async Task<TaskItem> ContinueAfterRelease(Task<TaskItem> released)
        {
            var task = await released.ConfigureAwait(false);
            if (AfterRelease is not null)
                await AfterRelease().ConfigureAwait(false);
            return task;
        }

        private async Task<TaskItem> ContinueAfterClaim(Task<TaskItem> claimed)
        {
            var task = await claimed.ConfigureAwait(false);
            if (AfterClaim is not null)
                await AfterClaim().ConfigureAwait(false);
            return task;
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubGitHubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
