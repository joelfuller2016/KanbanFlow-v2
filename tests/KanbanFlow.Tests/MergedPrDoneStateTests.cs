using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow.Tests;

public sealed class MergedPrDoneStateTests
{
    private const string IssueUrl = "https://github.com/owner/repo/issues/309";
    private const string PullUrl = "https://github.com/owner/repo/pull/614";
    private const string MirrorDescription =
        "<!-- kanbanflow-sync -->\n**Issue:** https://github.com/owner/repo/issues/309\n**State:** CLOSED · **Milestone:** none · **Labels:** none\n**Open PR:** none\n**Synced:** 2026-12-01T00:00:00.000Z\n**Content:** complete\n<!-- /kanbanflow-sync -->\n\nClosed by the merged pull.";

    [Fact]
    public async Task MirroredDoneCardShowsMergedChipFromPullLinkWithoutPipeline()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedMirroredDoneCardAsync(factory, pull: true);

        Assert.Equal("PR #614 merged", await FleetCardPull.MergedLabelAsync(factory, cache: null, taskId, WorkStatus.Done));
        Assert.Equal("PR #614 merged", (await FleetCardPull.MergedLabelsAsync(factory, cache: null, [taskId]))[taskId]);
    }

    [Fact]
    public async Task MirroredDoneCardWithoutMergedPullHasNoChip()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedMirroredDoneCardAsync(factory, pull: false);

        Assert.Null(await FleetCardPull.MergedLabelAsync(factory, cache: null, taskId, WorkStatus.Done));
        Assert.Empty(await FleetCardPull.MergedLabelsAsync(factory, cache: null, [taskId]));
    }

    [Fact]
    public async Task DonePipelineStoredOpenBecomesMergedOnPoll()
    {
        using var factory = new SqliteFileTestFactory();
        var taskId = await SeedDonePipelineAsync(factory, "open");
        var gitHub = new PullStateClient { Merged = true };
        await using var app = await StartFleetAsync(factory, gitHub);
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);

        await poller.PollAsync(default);

        Assert.True(gitHub.Reads > 0, "poll did not read the non-terminal Done pull request");
        await using var db = factory.CreateDbContext();
        var row = await db.FleetCardPipelines.SingleAsync(p => p.TaskId == taskId);
        Assert.Equal("done", row.Stage);
        Assert.Equal("merged", row.GitHubPrState);
        Assert.Equal("PR #614 merged", await FleetCardPull.MergedLabelAsync(factory, cache: null, taskId, WorkStatus.Done));
        Assert.True(gitHub.Reads > 0);
    }

    [Fact]
    public async Task PollDoesNotReadTerminalDonePipelines()
    {
        using var factory = new SqliteFileTestFactory();
        await SeedDonePipelineAsync(factory, "merged");
        await SeedDonePipelineAsync(factory, "closed", pullNumber: 615);
        var gitHub = new PullStateClient { Merged = true };
        await using var app = await StartFleetAsync(factory, gitHub);
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);

        await poller.PollAsync(default);

        Assert.Equal(0, gitHub.Reads);
        await using var db = factory.CreateDbContext();
        Assert.All(await db.FleetCardPipelines.ToListAsync(), row => Assert.Equal("done", row.Stage));
        Assert.Contains(await db.FleetCardPipelines.Select(p => p.GitHubPrState).ToListAsync(), state => state == "merged");
        Assert.Contains(await db.FleetCardPipelines.Select(p => p.GitHubPrState).ToListAsync(), state => state == "closed");
    }

    [Fact]
    public async Task SyncRecordsMergedCloserThenChipAppears_AndBackfillIsDryRunUntilApply()
    {
        var root = RepositorySource.Root();
        var dbPath = Path.Combine(Path.GetTempPath(), $"kanbanflow-merged-pr-{Guid.NewGuid():N}.db");
        var port = FreePort();
        var baseUrl = $"http://127.0.0.1:{port}";
        await SeedBoardFileAsync(dbPath);

        var ghDir = Path.Combine(Path.GetTempPath(), $"kanbanflow-gh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(ghDir);
        var closerMode = Path.Combine(ghDir, "closer-mode.txt");
        await File.WriteAllTextAsync(closerMode, "merged");
        await File.WriteAllTextAsync(Path.Combine(ghDir, "gh"), FakeGhScript(closerMode));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(ghDir, "gh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using var app = StartBoard(root, dbPath, baseUrl);
        try
        {
            await WaitForBoardAsync(app, baseUrl);

            var sync = await RunSyncAsync(root, baseUrl, ghDir, "sync", "--repos", "owner/repo", "--no-comments");
            Assert.Equal(0, sync.ExitCode);
            await AssertPullLinkAsync(dbPath, expectMerged: true);
            Assert.Equal("PR #614 merged", await ChipAsync(dbPath));
            Assert.Contains("Open PR:** none", await DescriptionAsync(dbPath));

            await File.WriteAllTextAsync(closerMode, "commit");
            var commitSync = await RunSyncAsync(root, baseUrl, ghDir, "sync", "--repos", "owner/repo", "--no-comments");
            Assert.Equal(0, commitSync.ExitCode);
            await AssertPullLinkAsync(dbPath, expectMerged: false);
            Assert.Null(await ChipAsync(dbPath));

            await File.WriteAllTextAsync(closerMode, "merged");
            var mergedAgain = await RunSyncAsync(root, baseUrl, ghDir, "sync", "--repos", "owner/repo", "--no-comments");
            Assert.Equal(0, mergedAgain.ExitCode);
            await AssertPullLinkAsync(dbPath, expectMerged: true);

            await File.WriteAllTextAsync(closerMode, "none");
            var noneSync = await RunSyncAsync(root, baseUrl, ghDir, "sync", "--repos", "owner/repo", "--no-comments");
            Assert.Equal(0, noneSync.ExitCode);
            await AssertPullLinkAsync(dbPath, expectMerged: false);
            Assert.Null(await ChipAsync(dbPath));

            await File.WriteAllTextAsync(closerMode, "merged");
            var dry = await RunSyncAsync(root, baseUrl, ghDir, "backfill-merged-prs", "--repos", "owner/repo");
            Assert.Equal(0, dry.ExitCode);
            Assert.Contains("card ", dry.Output);
            Assert.Contains("issue #309", dry.Output);
            Assert.Contains("PR #614", dry.Output);
            Assert.Contains("would write", dry.Output);
            Assert.Contains("totals:", dry.Output);
            await AssertPullLinkAsync(dbPath, expectMerged: false);

            var apply = await RunSyncAsync(root, baseUrl, ghDir, "backfill-merged-prs", "--repos", "owner/repo", "--apply");
            Assert.Equal(0, apply.ExitCode);
            await AssertPullLinkAsync(dbPath, expectMerged: true);
            Assert.Equal("PR #614 merged", await ChipAsync(dbPath));

            var again = await RunSyncAsync(root, baseUrl, ghDir, "backfill-merged-prs", "--repos", "owner/repo", "--apply");
            Assert.Equal(0, again.ExitCode);
            Assert.Contains("already linked", again.Output);
            Assert.Contains("wrote=0", again.Output);
            await using (var db = Open(dbPath))
                Assert.Equal(1, await db.ExternalWorkItemLinks.CountAsync(l => l.Kind == ExternalLinkKind.PullRequest));

            await File.WriteAllTextAsync(closerMode, "reopened");
            var reopen = await RunSyncAsync(root, baseUrl, ghDir, "sync", "--repos", "owner/repo", "--no-comments");
            Assert.Equal(0, reopen.ExitCode);
            await AssertPullLinkAsync(dbPath, expectMerged: false);
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(ghDir, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<int> SeedMirroredDoneCardAsync(SqliteFileTestFactory factory, bool pull)
    {
        await using var db = factory.CreateDbContext();
        var taskId = AddMirroredCard(db);
        await db.SaveChangesAsync();
        if (pull) db.ExternalWorkItemLinks.Add(PullLink(taskId));
        await db.SaveChangesAsync();
        return taskId;
    }

    private static async Task<int> SeedDonePipelineAsync(SqliteFileTestFactory factory, string state, int pullNumber = 614)
    {
        await using var db = factory.CreateDbContext();
        SchemaPatcher.EnsureFleetCoordinationTables(db);
        FleetHandoffPipelineSchema.EnsureSchema(db);
        var project = new Project { Name = "Fleet", ReadinessPolicy = ReadinessPolicy.Off };
        var feature = new Feature { Name = "Work", Project = project };
        var task = new TaskItem { Name = "Done card", Feature = feature, Status = WorkStatus.Done };
        db.AddRange(project, feature, task);
        await db.SaveChangesAsync();
        var pullUrl = $"https://github.com/owner/repo/pull/{pullNumber}";
        db.FleetCardPipelines.Add(new FleetCardPipeline
        {
            TaskId = task.Id,
            ProjectId = project.Id,
            Stage = "done",
            GitHubPrUrl = pullUrl,
            GitHubPrState = state
        });
        db.FleetTaskHandoffs.Add(new FleetTaskHandoff
        {
            TaskId = task.Id,
            AgentName = "agent",
            Summary = "Packet",
            Packet = true,
            PrUrl = pullUrl,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return task.Id;
    }

    private static async Task SeedBoardFileAsync(string dbPath)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        SchemaPatcher.EnsureExternalWorkItemTables(db);
        AddMirroredCard(db);
        await db.SaveChangesAsync();
    }

    private static int AddMirroredCard(AppDbContext db)
    {
        var project = new Project
        {
            Name = "Mirror",
            Description = "<!-- github-node: R_repo -->\n<!-- github: owner/repo -->",
            ReadinessPolicy = ReadinessPolicy.Off
        };
        var feature = new Feature { Name = "Unsorted", Project = project };
        var task = new TaskItem
        {
            Name = "Mirrored issue",
            Feature = feature,
            Status = WorkStatus.Done,
            Description = MirrorDescription
        };
        db.AddRange(project, feature, task);
        db.SaveChanges();
        db.ExternalWorkItemLinks.Add(new ExternalWorkItemLink
        {
            TaskId = task.Id,
            Provider = ExternalProvider.GitHub,
            Kind = ExternalLinkKind.Issue,
            State = ExternalLinkState.Active,
            RepositoryExternalId = "R_repo",
            RepositoryOwner = "owner",
            RepositoryName = "repo",
            ExternalNodeId = "I_309",
            ExternalNumber = 309,
            Url = IssueUrl
        });
        return task.Id;
    }

    private static ExternalWorkItemLink PullLink(int taskId) => new()
    {
        TaskId = taskId,
        Provider = ExternalProvider.GitHub,
        Kind = ExternalLinkKind.PullRequest,
        State = ExternalLinkState.Active,
        RepositoryExternalId = "R_repo",
        RepositoryOwner = "owner",
        RepositoryName = "repo",
        ExternalNodeId = "PR_614",
        ExternalNumber = 614,
        Url = PullUrl,
        PullState = "merged"
    };

    private static async Task<WebApplication> StartFleetAsync(SqliteFileTestFactory factory, IGitHubReadClient gitHub)
    {
        await using (var db = factory.CreateDbContext())
        {
            SchemaPatcher.EnsureFleetCoordinationTables(db);
            FleetHandoffPipelineSchema.EnsureSchema(db);
        }
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IGitHubReadClient>(gitHub);
        builder.Services.AddSingleton(GitHubRepoAllowlist.AllowAll);
        builder.Services.AddSingleton<GitHubReadCache>();
        builder.Services.AddScoped<FleetDeploymentStore>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString + ";Default Timeout=5"));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddScoped<WorkerLeaseService>();
        builder.Services.AddScoped<WorkerActionService>();
        builder.Services.AddScoped<FleetLiveService>();
        builder.Services.AddScoped<FleetPhaseEventStore>();
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetWorkQueueStore>();
        builder.Services.AddScoped<FleetWorkQueueService>();
        builder.Services.AddScoped<FleetHandoffStore>();
        builder.Services.AddScoped<FleetCardEventStore>();
        builder.Services.AddScoped<FleetHandoffPipelineService>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-merged-pr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        builder.Services.AddSingleton(new TaskAttachmentStorage(attachments));
        builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
        builder.Services.AddScoped<FleetAssignService>();
        builder.Services.AddLogging();
        var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            SchemaPatcher.EnsureFleetCoordinationTables(context);
            SchemaPatcher.EnsureFleetPhase3Schema(context);
            FleetWorkQueueSchema.EnsureSchema(context);
            FleetHandoffPipelineSchema.EnsureSchema(context);
        }
        await app.StartAsync();
        return app;
    }

    private static BoardProcess StartBoard(string root, string dbPath, string baseUrl)
    {
        // CI builds Release and tests with --no-build -c Release, so `dotnet run` would look for a
        // Debug binary that is not there. Launch whichever configuration was actually built.
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{BuiltAppDll(root)}\" --urls {baseUrl}",
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.Environment["KANBANFLOW_DB_PATH"] = dbPath;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start KanbanFlow.");
        var board = new BoardProcess(process);
        process.OutputDataReceived += (_, e) => board.Append(e.Data);
        process.ErrorDataReceived += (_, e) => board.Append(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return board;
    }

    private static string BuiltAppDll(string root)
    {
        var debug = Path.Combine(root, "src/KanbanFlow/bin/Debug/net10.0/KanbanFlow.dll");
        var release = Path.Combine(root, "src/KanbanFlow/bin/Release/net10.0/KanbanFlow.dll");
        var debugExists = File.Exists(debug);
        var releaseExists = File.Exists(release);
        if (debugExists && releaseExists)
            return File.GetLastWriteTimeUtc(release) >= File.GetLastWriteTimeUtc(debug) ? release : debug;
        if (releaseExists) return release;
        if (debugExists) return debug;
        throw new InvalidOperationException("KanbanFlow has not been built. Build the app before this test.");
    }

    private static async Task WaitForBoardAsync(BoardProcess app, string baseUrl)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(60);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            if (app.Process.HasExited)
                throw new InvalidOperationException($"KanbanFlow exited before listening at {baseUrl}. {app.Output}");
            try
            {
                using var response = await client.GetAsync($"{baseUrl}/api/projects");
                if (response.IsSuccessStatusCode) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                last = ex;
            }
            await Task.Delay(250);
        }
        throw new TimeoutException($"KanbanFlow did not start at {baseUrl}. {last?.Message} {app.Output}");
    }

    private sealed class BoardProcess(Process process) : IDisposable
    {
        private readonly StringBuilder output = new();
        public Process Process { get; } = process;
        public string Output
        {
            get { lock (output) return output.ToString(); }
        }

        public void Append(string? line)
        {
            if (line is null) return;
            lock (output) output.AppendLine(line);
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            Process.Dispose();
        }
    }

    private static async Task<(int ExitCode, string Output)> RunSyncAsync(string root, string baseUrl, string ghDir, params string[] args)
    {
        var start = new ProcessStartInfo
        {
            FileName = "node",
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(Path.Combine(root, "scripts/portfolio-sync.mjs"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["KANBANFLOW_API_URL"] = baseUrl;
        start.Environment["PATH"] = ghDir + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start portfolio-sync.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout + await stderr;
        Assert.True(process.ExitCode == 0, output);
        return (process.ExitCode, output);
    }

    private static async Task AssertPullLinkAsync(string dbPath, bool expectMerged)
    {
        await using var db = Open(dbPath);
        var pulls = await db.ExternalWorkItemLinks.Where(l => l.Kind == ExternalLinkKind.PullRequest).ToListAsync();
        if (!expectMerged)
        {
            Assert.Empty(pulls);
            return;
        }
        var pull = Assert.Single(pulls);
        Assert.Equal(PullUrl, pull.Url);
        Assert.Equal("merged", pull.PullState);
        Assert.Equal(614, pull.ExternalNumber);
        Assert.Equal(1, await db.ExternalWorkItemLinks.CountAsync(l => l.Kind == ExternalLinkKind.Issue));
    }

    private static async Task<string?> ChipAsync(string dbPath)
    {
        var factory = new FileFactory(dbPath);
        var taskId = await TaskIdAsync(dbPath);
        return await FleetCardPull.MergedLabelAsync(factory, cache: null, taskId, WorkStatus.Done);
    }

    private static async Task<string> DescriptionAsync(string dbPath)
    {
        await using var db = Open(dbPath);
        return (await db.Tasks.SingleAsync()).Description ?? "";
    }

    private static async Task<int> TaskIdAsync(string dbPath)
    {
        await using var db = Open(dbPath);
        return (await db.Tasks.SingleAsync()).Id;
    }

    private static AppDbContext Open(string dbPath) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void TryDelete(string dbPath)
    {
        try { File.Delete(dbPath); } catch (IOException) { }
    }

    private static string FakeGhScript(string closerModePath) => $$"""
        #!/usr/bin/env node
        const fs = require("fs");
        const args = process.argv.slice(2);
        const mode = fs.readFileSync({{JsonSerializer.Serialize(closerModePath)}}, "utf8").trim();
        const issue = (state) => ([{
          id: "I_309", number: 309, url: "https://github.com/owner/repo/issues/309",
          state, title: "Mirrored issue", body: "Closed by the merged pull.",
          labels: [], milestone: null
        }]);
        if (args[0] === "issue" && args[1] === "list") {
          const state = args[args.indexOf("--state") + 1];
          if (mode === "reopened") process.stdout.write(JSON.stringify(state === "open" ? issue("OPEN") : []));
          else process.stdout.write(JSON.stringify(state === "closed" ? issue("CLOSED") : []));
          process.exit(0);
        }
        if (args[0] === "pr" && args[1] === "list") {
          process.stdout.write("[]");
          process.exit(0);
        }
        if (args[0] === "api" && args[1] === "repos/owner/repo") {
          process.stdout.write(JSON.stringify({ node_id: "R_repo", name: "repo", full_name: "owner/repo", owner: { login: "owner" } }));
          process.exit(0);
        }
        if (args[0] === "api" && args[1] === "graphql") {
          const pull = { __typename: "PullRequest", id: "PR_614", number: 614, url: "https://github.com/owner/repo/pull/614", merged: true, mergedAt: "2026-12-01T00:00:00Z", state: "MERGED", repository: { id: "R_repo", nameWithOwner: "owner/repo" } };
          let closer = null;
          let refs = [];
          let state = "CLOSED";
          if (mode === "merged") { closer = pull; refs = [pull]; }
          if (mode === "commit") { closer = { __typename: "Commit", oid: "abc" }; refs = [pull]; }
          if (mode === "reopened") state = "OPEN";
          process.stdout.write(JSON.stringify({ data: { repository: { issue: {
            state,
            timelineItems: { nodes: closer ? [{ closer }] : [] },
            closedByPullRequestsReferences: { nodes: refs }
          } } } }));
          process.exit(0);
        }
        process.stderr.write("unexpected gh " + args.join(" "));
        process.exit(1);
        """;

    private sealed class FileFactory(string dbPath) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => Open(dbPath);
    }

    private sealed class PullStateClient : IGitHubReadClient
    {
        public bool Merged { get; set; }
        public int Reads { get; private set; }

        public Task<string?> ResolveCredentialAsync(CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<string> GetAsync(string url, string? credential, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Body(url));
        }

        public Task<GitHubReadResponse> GetConditionalAsync(string url, string? credential, string? etag, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new GitHubReadResponse(Body(url), "etag", false));
        }

        private string Body(string url)
        {
            if (url.Contains("/reviews?", StringComparison.Ordinal)) return "[]";
            if (url.Contains("/pulls/", StringComparison.Ordinal))
            {
                var number = url.Contains("/pulls/615", StringComparison.Ordinal) ? 615 : 614;
                return JsonSerializer.Serialize(new
                {
                    number,
                    @base = new { @ref = "master" },
                    head = new { sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
                    merged = Merged,
                    merge_commit_sha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    state = Merged ? "closed" : "open",
                    draft = false
                });
            }
            if (url.Contains("/rules/branches/", StringComparison.Ordinal)) return "[]";
            if (url.Contains("/protection/", StringComparison.Ordinal)) return """{"checks":[],"contexts":[]}""";
            if (url.Contains("/branches/", StringComparison.Ordinal)) return """{"protection":{"required_status_checks":{"contexts":[]}}}""";
            if (url.Contains("/check-runs?", StringComparison.Ordinal)) return """{"check_runs":[]}""";
            return "[]";
        }
    }
}
