using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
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
    public async Task ComposerOverlaysHeartbeatJobsOntoFleetEvenWithoutTheDaemon()
    {
        using var factory = new SqliteFileTestFactory();
        var options = new FleetWorkerOptions { AzureVmDiscoveryEnabled = false };
        var store = new FleetHeartbeatStore(factory, TimeProvider.System, options);
        await store.RecordAsync(new FleetHeartbeatRequest(
            "T00FJLE", 12, 9.5, 80, 0, 1, "feat/lease", 1841, "worker", false, null, null), default);
        var azure = new AzureVmDiscovery(options, LoggerFactory.Create(_ => { }).CreateLogger<AzureVmDiscovery>());
        var composer = new FleetLiveComposer(store, azure, TimeProvider.System);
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
        var composer = new FleetLiveComposer(store, azure, clock);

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

        var cache = new GitHubReadCache(client, new FleetWorkerOptions(), clock,
            LoggerFactory.Create(_ => { }).CreateLogger<GitHubReadCache>());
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

        var cache = new GitHubReadCache(client, new FleetWorkerOptions(), clock,
            LoggerFactory.Create(_ => { }).CreateLogger<GitHubReadCache>());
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

        var stillPartial = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.True(stillPartial.Cache.Stale);
        Assert.Equal(first.Cache.CachedAt, stillPartial.Cache.CachedAt);
        Assert.Equal("src/KanbanFlow/Program.cs", Assert.Single(stillPartial.PathLocks).Path);

        client.FailUrlContains = null;
        var recovered = await cache.GetSnapshotAsync("brew", "topia", default);
        Assert.False(recovered.Cache.Stale);
        Assert.Equal("src/KanbanFlow/Program.cs", Assert.Single(recovered.PathLocks).Path);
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

        var cache = new GitHubReadCache(client, new FleetWorkerOptions(), clock,
            LoggerFactory.Create(_ => { }).CreateLogger<GitHubReadCache>());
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

        var cache = new GitHubReadCache(client, new FleetWorkerOptions(), clock,
            LoggerFactory.Create(_ => { }).CreateLogger<GitHubReadCache>());
        var snapshot = await cache.GetSnapshotAsync("brew", "topia", default);

        Assert.False(snapshot.Cache.Stale);
        Assert.Equal(51, snapshot.Pulls.Count);
        Assert.Equal(51, snapshot.Checks.Count);
        Assert.Equal("check-51", snapshot.Checks[^1].Name);
        Assert.Equal(101, snapshot.PathLocks.Count);
        Assert.Contains(snapshot.PathLocks, p => p.Path == "src/file-101.cs");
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

        var cache = new GitHubReadCache(client, new FleetWorkerOptions(), clock,
            LoggerFactory.Create(_ => { }).CreateLogger<GitHubReadCache>());
        var snapshot = await cache.GetSnapshotAsync("brew", "topia", default);

        Assert.True(snapshot.Cache.Stale);
        Assert.Equal(GitHubReadCache.PaginationCapError, snapshot.Cache.Error);
        Assert.Equal(GitHubReadCache.MaxFilePages * GitHubReadCache.FilesPerPage, snapshot.PathLocks.Count);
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
            cardId = taskId,
            actor = "dell-worker"
        });
        Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);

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

    private static string PullJson(int number, string? sha)
    {
        var head = sha is null
            ? $"{{\"ref\":\"feat/{number}\"}}"
            : $"{{\"ref\":\"feat/{number}\",\"sha\":\"{sha}\"}}";
        return $"{{\"number\":{number},\"title\":\"PR {number}\",\"html_url\":\"https://github.com/brew/topia/pull/{number}\",\"draft\":false,\"head\":{head},\"user\":{{\"login\":\"joel\"}}}}";
    }

    private static string CheckRunsJson(IEnumerable<string> names) =>
        "{\"check_runs\":[" + string.Join(",", names.Select(name => $"{{\"name\":\"{name}\",\"status\":\"completed\",\"conclusion\":\"success\"}}")) + "]}";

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

    private static async Task<WebApplication> StartAsync(SqliteFileTestFactory factory)
    {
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
        builder.Services.AddSingleton<GitHubReadCache>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<WorkerLeaseService>();
        builder.Services.AddLogging();
        var app = builder.Build();
        app.MapFleetWorkerEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class ScriptedGitHubClient : IGitHubReadClient
    {
        private readonly Dictionary<string, string> responses = new(StringComparer.Ordinal);
        private int calls;
        public int Calls => calls;
        public bool FailNext { get; set; }
        public string? FailUrlContains { get; set; }
        public TimeSpan Delay { get; set; }

        public void Enqueue(string url, string body) => responses[url] = body;

        public async Task<string> GetAsync(string url, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            if (Delay > TimeSpan.Zero)
                await Task.Delay(Delay, ct);
            if (FailNext || (FailUrlContains is string fragment && url.Contains(fragment, StringComparison.Ordinal)))
                throw new HttpRequestException("network down");
            if (!responses.TryGetValue(url, out var body))
                throw new GitHubReadException("GitHub API returned 404.", 404);
            return body;
        }
    }
}
