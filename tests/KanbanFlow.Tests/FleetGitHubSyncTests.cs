using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public sealed partial class FleetHandoffPipelineTests
{
    private const string HeadSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string MergedSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static async Task PassQaAsync(HttpClient client, int taskId, string? findings = null)
    {
        (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/qa",
            new { environment = "TEST", passed = true, findings, actor = "owner" })).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("QA not applicable: docs-only change", "QA not applicable: docs-only change")]
    [InlineData("Verified on TEST", "QA passed on TEST: Verified on TEST")]
    public async Task ExplicitQaSurvivesPendingChecksAndReportsFindings(string findings, string expectedMessage)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient();
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
        await poller.PollAsync(default);
        await PassQaAsync(client, taskId, findings);
        await poller.PollAsync(default);

        await using var db = factory.CreateDbContext();
        var qa = await db.FleetCardEvents.SingleAsync(e => e.Kind == FleetCardEventKinds.Qa);
        Assert.Equal(expectedMessage, qa.Message);
        var row = await db.FleetCardPipelines.SingleAsync();
        Assert.Equal("pending", row.GitHubChecks);
        Assert.True(row.QaPassed);
        Assert.Equal(findings, row.QaFindings);
        Assert.Equal("deploy", row.Stage);
    }

    [Fact]
    public async Task GitHubPollAdvancesTheBuildPacketThroughReviewAndQaAndDoesNotRepeatMilestonesAfterRestart()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient();
        await using (var app = await StartAsync(factory, gitHubClient: gitHub))
        {
            using var client = Client(app);
            await AdvanceToAsync(client, projectId, taskId, "review");
            using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
            await poller.PollAsync(default);
            var card = (await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief")).GetProperty("pipeline");
            Assert.Equal("qa", card.GetProperty("stage").GetString());
            Assert.Equal("approved", card.GetProperty("reviewVerdict").GetString());
            Assert.Equal("pending", card.GetProperty("gitHubChecks").GetString());
            Assert.Null(card.GetProperty("mergeSha").GetString()); // GitHub can supply a test merge SHA on an open PR.

            gitHub.CheckResult = "success";
            await poller.PollAsync(default);
            Assert.True(gitHub.ConditionalReads > 0);
            card = (await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief")).GetProperty("pipeline");
            Assert.Equal("pass", card.GetProperty("gitHubChecks").GetString());
            Assert.Equal("qa", card.GetProperty("stage").GetString());
            Assert.Equal(JsonValueKind.Null, card.GetProperty("qaPassed").ValueKind);
            await using var db = factory.CreateDbContext();
            Assert.False(await db.FleetCardEvents.AnyAsync(e => e.Message.Contains("Requeued for deploy") || e.Message.Contains("Awaiting deploy")));

            await PassQaAsync(client, taskId);
            await poller.PollAsync(default);
            Assert.True(await db.FleetCardEvents.AnyAsync(e => e.Message.Contains("Requeued for deploy")));
            card = (await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief")).GetProperty("pipeline");
            Assert.Equal("deploy", card.GetProperty("stage").GetString());
            Assert.True(card.GetProperty("qaPassed").GetBoolean());
            Assert.Equal("TEST", card.GetProperty("qaEnvironment").GetString());
        }
        var token = Guid.NewGuid().ToString("N");
        await using (var restarted = await StartAsync(factory, token, gitHub))
        {
            using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(restarted.Services);
            await poller.PollAsync(default);
            gitHub.Closed = true;
            await poller.PollAsync(default);
            await using var db = factory.CreateDbContext();
            Assert.Null((await db.FleetCardPipelines.AsNoTracking().SingleAsync()).MergeSha);
            gitHub.Merged = true;
            await poller.PollAsync(default);
            var merged = await db.FleetCardPipelines.AsNoTracking().SingleAsync();
            Assert.Equal("deploy", merged.Stage);
            Assert.Equal(MergedSha, merged.MergeSha);
            var comments = await db.TaskComments.Where(c => c.Author == "github-sync").Select(c => c.Text).ToListAsync();
            Assert.Single(comments, s => s.Contains("opened"));
            Assert.Single(comments, s => s.Contains("automated review") && s.Contains("approved"));
            Assert.Single(comments, s => s.Contains("checks") && s.Contains("passed"));
            Assert.Single(comments, s => s.Contains("closed without merging"));
            Assert.Single(comments, s => s.Contains($"merged at {MergedSha}"));
            using var hub = Client(restarted);
            hub.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var deploy = new FleetDeploymentWrite("PROD", "hub-42", MergedSha, "https://hub.example/builds/42", "succeeded");
            (await hub.PostAsJsonAsync($"/api/fleet/cards/{taskId}/deploy", deploy)).EnsureSuccessStatusCode();
            await poller.PollAsync(default);
            Assert.Equal("deploy", (await db.FleetCardPipelines.AsNoTracking().SingleAsync()).Stage);
            (await hub.PostAsJsonAsync($"/api/fleet/cards/{taskId}/approve-deploy", new { actor = "owner", ownerApproved = true }))
                .EnsureSuccessStatusCode();
            await poller.PollAsync(default);
            Assert.Equal(WorkStatus.Done, (await db.Tasks.AsNoTracking().SingleAsync()).Status);
            Assert.Single(await db.FleetCleanupItems.Where(c => c.TaskId == taskId).ToListAsync());
        }
    }

    [Theory]
    [InlineData("CHANGES_REQUESTED", "success", "changes")]
    [InlineData("APPROVED", "failure", "fail")]
    [InlineData(null, "failure", "fail")]
    public async Task GitHubReviewChangesAndFailedRequiredChecksReturnWorkToBuildOnce(
        string? review, string result, string expectedEvidence)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient { ReviewState = review, CheckResult = result };
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
        await poller.PollAsync(default);
        await poller.PollAsync(default);
        await using var db = factory.CreateDbContext();
        var pipeline = await db.FleetCardPipelines.SingleAsync();
        Assert.Equal("build", pipeline.Stage);
        Assert.Equal(expectedEvidence, result == "failure" ? pipeline.GitHubChecks : pipeline.GitHubReview);
        Assert.Equal(WorkStatus.InProgress, (await db.Tasks.SingleAsync()).Status);
        var comments = await db.TaskComments.Where(c => c.Author == "github-sync").Select(c => c.Text).ToListAsync();
        Assert.Single(comments, s => s.Contains(result == "failure" ? "failed" : "requested changes"));
    }

    [Theory]
    [InlineData(WorkStatus.Review, "review")]
    [InlineData(WorkStatus.Todo, "build")]
    public async Task ReopenedLegacyDoneCardRequeuesAndCanSyncAgain(WorkStatus status, string stage)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient { CheckResult = "success", Merged = true };
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "deploy");
        await using var db = factory.CreateDbContext();
        (await db.Projects.SingleAsync()).FleetMergedIsEnough = true;
        (await db.Tasks.SingleAsync()).Status = WorkStatus.Done;
        var row = await db.FleetCardPipelines.SingleAsync();
        row.Stage = "done";
        row.DeployApproved = true;
        (await db.FleetWorkQueueItems.SingleAsync(i => i.Status == "queued")).Status = "done";
        await db.SaveChangesAsync();
        await new TaskService(factory).ChangeStatusAsync(taskId, status, "owner");
        await db.Entry(row).ReloadAsync();
        Assert.Equal(stage, row.Stage);
        Assert.False(row.ReviewRecorded);
        Assert.Null(row.QaPassed);
        Assert.False(row.DeployApproved);
        Assert.Equal(stage, (await db.FleetWorkQueueItems.SingleAsync(i => i.Status == "queued")).Stage);
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
        await poller.PollAsync(default);
        await db.Entry(row).ReloadAsync();
        Assert.Equal(MergedSha, row.MergeSha);
        if (status == WorkStatus.Review)
        {
            Assert.Equal("qa", row.Stage);
            Assert.Null(row.QaPassed);
            await PassQaAsync(client, taskId);
            await poller.PollAsync(default);
            await db.Entry(row).ReloadAsync();
        }
        Assert.Equal(status == WorkStatus.Review ? "done" : "build", row.Stage);
    }

    [Fact]
    public async Task AutomatedCommentCompletesReviewButDoneWaitsForFormalApproval()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient { ReviewState = "COMMENTED", CheckResult = "success", Merged = true };
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");
        await using var db = factory.CreateDbContext();
        var project = await db.Projects.SingleAsync();
        project.FleetMergedIsEnough = true;
        await db.SaveChangesAsync();
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
        await poller.PollAsync(default);
        // Keep the review gate isolated from missing-deployer alerts after QA passes.
        var beats = app.Services.GetRequiredService<FleetHeartbeatStore>();
        await beats.RecordAsync(new("Dell", null, null, null, null, null, null, null, null, null, null, null,
            Lanes: JsonSerializer.SerializeToElement(new[] { new { laneId = "deploy", state = "idle", role = "deployer" } })), default);
        var inbox = new NeedsYouService(factory, TimeProvider.System, app.Configuration, heartbeats: beats);
        var decision = (await FleetDecision.ReadAsync(db, null, default))[taskId];
        Assert.Equal("qa", decision.Stage);
        Assert.Null(decision.Primary);
        var reminder = Assert.Single((await inbox.GetAsync()).Items);
        Assert.True(reminder.IsPullReview);
        Assert.Equal(decision.PrUrl, reminder.ActionUrl);
        await PassQaAsync(client, taskId);
        await poller.PollAsync(default);
        var pipeline = await db.FleetCardPipelines.AsNoTracking().SingleAsync();
        Assert.Equal("deploy", pipeline.Stage);
        Assert.True(pipeline.ReviewRecorded);
        Assert.Equal("automated", pipeline.ReviewVerdict);
        Assert.True(Assert.Single((await inbox.GetAsync()).Items).IsPullReview);
        var formal = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/review", new { reviewer = "owner", verdict = "approved" });
        Assert.Equal(HttpStatusCode.OK, formal.StatusCode);
        Assert.Empty((await inbox.GetAsync()).Items);
        await poller.PollAsync(default);
        Assert.Equal(WorkStatus.Done, (await db.Tasks.AsNoTracking().SingleAsync()).Status);
    }

    [Theory]
    [InlineData(false, "review")]
    [InlineData(true, "qa")]
    public async Task ChangedHeadOrReplacementPrInvalidatesConsentAndRequeuesOnce(bool replacePr, string expectedStage)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient { CheckResult = "success" };
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
        await poller.PollAsync(default);
        await PassQaAsync(client, taskId);
        await poller.PollAsync(default);
        (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/approve-deploy", new { actor = "owner", ownerApproved = true }))
            .EnsureSuccessStatusCode();
        await using var db = factory.CreateDbContext();
        var row = await db.FleetCardPipelines.SingleAsync();
        Assert.True(row.ReviewRecorded && row.QaPassed == true && row.DeployApproved);
        db.FleetDeployments.Add(new FleetDeployment { TaskId = taskId, Environment = "PROD", BuildId = "42",
            Sha = MergedSha, Url = "https://hub.example/builds/42", Status = "succeeded", ReceivedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        if (replacePr)
        {
            // Same SHA and a current approval on a different PR. QA must start over.
            var packet = Packet(taskId, "deploy");
            (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff",
                packet with { PrUrl = packet.PrUrl.Replace("/718", "/719") })).EnsureSuccessStatusCode();
        }
        else
            gitHub.Head = new string('c', 40); // The review still references the previous head.
        gitHub.CheckResult = null;
        gitHub.Merged = true;
        await poller.PollAsync(default);
        var milestones = await db.TaskComments.CountAsync(c => c.Author == "github-sync");
        await poller.PollAsync(default);
        await db.Entry(row).ReloadAsync();
        Assert.Equal(expectedStage, row.Stage);
        Assert.Equal(expectedStage, (await db.FleetWorkQueueItems.SingleAsync(i => i.Status == "queued")).Stage);
        Assert.Equal(replacePr, row.ReviewRecorded);
        Assert.Null(row.QaPassed);
        Assert.False(row.DeployApproved);
        Assert.Null(row.DeployApprovedAt);
        Assert.Null(row.DeployApprovedBy);
        Assert.Equal(milestones, await db.TaskComments.CountAsync(c => c.Author == "github-sync"));
        Assert.Equal(1, await db.TaskComments.CountAsync(c => c.Author == "github-sync" && c.Text.Contains("merged at")));
        await Assert.ThrowsAsync<ValidationException>(() => new TaskService(factory).ChangeStatusAsync(taskId, WorkStatus.Done, "owner"));
        Assert.NotEqual(WorkStatus.Done, (await db.Tasks.SingleAsync()).Status);
    }

    [Fact]
    public async Task DismissalReopensReviewAndItsDispatchAfterTheGitHubChecksPassed()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient { CheckResult = "success" };
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
        await poller.PollAsync(default);
        gitHub.ReviewState = "DISMISSED";
        await poller.PollAsync(default);
        await using var db = factory.CreateDbContext();
        var row = await db.FleetCardPipelines.SingleAsync();
        Assert.Equal("review", row.Stage);
        Assert.False(row.ReviewRecorded);
        Assert.Equal("review", (await db.FleetWorkQueueItems.SingleAsync(i => i.Status == "queued")).Stage);
    }

    [Theory]
    [InlineData("build", false)]
    [InlineData("review", false)]
    [InlineData("build", true)]
    [InlineData("review", true)]
    public async Task FailedSuccessorRestoresLeasedDispatchAndStatus(string stage, bool viaRelease)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, stage);
        if (stage == "review")
        {
            (await client.PostAsJsonAsync("/api/fleet/next", new
            {
                machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "reviewer"
            })).EnsureSuccessStatusCode();
            (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/review", new { reviewer = "owner", verdict = "approved" }))
                .EnsureSuccessStatusCode();
            (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId, stage))).EnsureSuccessStatusCode();
        }
        await using var db = factory.CreateDbContext();
        var lease = await db.FleetTaskLeases.AsNoTracking().SingleAsync();
        var before = await db.Tasks.AsNoTracking().SingleAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_successor BEFORE INSERT ON FleetWorkQueueItems
            BEGIN SELECT RAISE(ABORT, 'simulated queue failure'); END
            """);
        using var scope = app.Services.CreateScope();
        async Task Advance()
        {
            if (viaRelease)
                await scope.ServiceProvider.GetRequiredService<FleetLeaseStore>().ReleaseAsync(taskId, new(lease.MachineId, lease.LaneId));
            else
                await scope.ServiceProvider.GetRequiredService<FleetHandoffPipelineService>().AdvanceAsync(taskId, new("runner"));
        }
        await Assert.ThrowsAsync<DbUpdateException>(Advance);
        Assert.Equal(stage, (await db.FleetCardPipelines.AsNoTracking().SingleAsync()).Stage);
        Assert.Equal(lease.Id, (await db.FleetTaskLeases.AsNoTracking().SingleAsync()).Id);
        Assert.False(await db.FleetTaskLeaseHistories.AnyAsync(h => h.LeaseId == lease.Id));
        Assert.Equal(stage, (await db.FleetWorkQueueItems.AsNoTracking().SingleAsync(i => i.Status == "dispatched")).Stage);
        var after = await db.Tasks.AsNoTracking().SingleAsync();
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.ClaimedBy, after.ClaimedBy);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_successor");
        await Advance();
        Assert.False(await db.FleetTaskLeases.AnyAsync());
        Assert.Equal(stage == "build" ? "review" : "qa", (await db.FleetWorkQueueItems.SingleAsync(i => i.Status == "queued")).Stage);
    }

    [Fact]
    public async Task FailedQueueWriteRollsBackStageAndRetryUsesTheSavedEvidenceOnce()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient();
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");
        await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_qa BEFORE INSERT ON FleetWorkQueueItems WHEN NEW.Stage = 'qa'
            BEGIN SELECT RAISE(ABORT, 'simulated queue failure'); END
            """);
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
        await poller.PollAsync(default);
        Assert.Equal("review", (await db.FleetCardPipelines.AsNoTracking().SingleAsync()).Stage);
        Assert.Equal("review", (await db.FleetWorkQueueItems.AsNoTracking().SingleAsync(i => i.Status == "queued")).Stage);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_qa");
        await poller.PollAsync(default);
        Assert.Equal("qa", (await db.FleetCardPipelines.AsNoTracking().SingleAsync()).Stage);
        Assert.Equal("qa", (await db.FleetWorkQueueItems.AsNoTracking().SingleAsync(i => i.Status == "queued")).Stage);
        Assert.Equal(1, await db.TaskComments.CountAsync(c => c.Author == "github-sync" && c.Text.Contains("automated review")));
    }

    [Theory]
    [InlineData(9, "success", null, false, "pending")]
    [InlineData(7, "failure", null, false, "pass")]
    [InlineData(5, "success", null, true, "unknown")]
    [InlineData(0, null, "success", false, "pass")]
    [InlineData(0, "success", "failure", false, "fail")]
    [InlineData(null, "success", "failure", false, "fail")]
    [InlineData(5, "success", "failure", false, "unknown")]
    public async Task RequiredChecksRespectAppBindingsAndUnreadableProtection(
        int? appId, string? run, string? status, bool denied, string expected)
    {
        using var factory = new SqliteFileTestFactory();
        await SeedAsync(factory);
        var gitHub = new FleetGitHubClient
        {
            RequiredApp = appId, CheckResult = run, CommitStatus = status, ProtectionError = denied ? 403 : null
        };
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        var cache = app.Services.GetRequiredService<GitHubReadCache>();
        Assert.True(FleetPullLink.TryParse(Packet(1).PrUrl, out var link));
        var facts = await cache.ReadFleetPullAsync(link, default);
        Assert.Equal(expected, facts.Checks);
    }

    [Theory]
    [InlineData(403, "[]", "unknown")]
    [InlineData(404, null, "unknown")]
    [InlineData(404, "[]", "none")]
    [InlineData(404, """[{"type":"required_status_checks","parameters":{"required_status_checks":[{"context":"build","integration_id":7}]}}]""", "pass")]
    public async Task MissingOrUnreadableProtectionRespectsRulesAndManualTestQa(int classicError, string? rules, string expected)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        var gitHub = new FleetGitHubClient { ProtectionError = classicError, Rules = rules, CheckResult = "failure" };
        await using var app = await StartAsync(factory, gitHubClient: gitHub);
        using var client = Client(app);
        await AdvanceToAsync(client, projectId, taskId, "review");
        using var poller = ActivatorUtilities.CreateInstance<FleetGitHubSyncService>(app.Services);
        await poller.PollAsync(default);
        await using var db = factory.CreateDbContext();
        var row = await db.FleetCardPipelines.SingleAsync();
        Assert.Equal(expected, row.GitHubChecks);
        Assert.Equal("qa", row.Stage);
        Assert.Null(row.QaPassed);
        await PassQaAsync(client, taskId);
        await poller.PollAsync(default);
        await db.Entry(row).ReloadAsync();
        Assert.Equal("deploy", row.Stage);
        Assert.True(row.QaPassed);
    }

    [Fact]
    public void CurrentReviewHonorsBlockingReviewersHeadDismissalsAndBotComments()
    {
        object Review(long id, string login, string state, string commit = HeadSha) =>
            new { id, user = new { login }, state, commit_id = commit };
        GitHubFleetReview? Read(params object[] reviews) =>
            GitHubReadCache.CurrentReview(JsonSerializer.SerializeToElement(reviews).EnumerateArray(), HeadSha);
        var request = Review(1, "reviewer", "CHANGES_REQUESTED");
        var approved = Review(2, "other-reviewer", "APPROVED");
        Assert.Equal("changes", Read(request, approved)?.Verdict);
        Assert.Equal("approved", Read(request, approved, Review(3, "reviewer", "DISMISSED"))?.Verdict);
        Assert.Null(Read(Review(4, "reviewer", "APPROVED", MergedSha)));
        var comment = Read(Review(5, "copilot-pull-request-reviewer[bot]", "COMMENTED"));
        Assert.True(comment?.Automated);
        Assert.Equal("automated", comment?.Verdict);
        Assert.Equal("changes", Read(request, Review(6, "chatgpt-codex-connector[bot]", "COMMENTED"))?.Verdict);
    }

    private sealed class FleetGitHubClient : IGitHubReadClient
    {
        public string Head { get; set; } = HeadSha;
        public string? ReviewState { get; set; } = "APPROVED";
        public string? CheckResult { get; set; }
        public long? RequiredApp { get; init; } = 5;
        public string? CommitStatus { get; init; }
        public int? ProtectionError { get; init; }
        public string? Rules { get; init; } = "[]";
        public bool Closed { get; set; }
        public bool Merged { get; set; }
        public int ConditionalReads { get; private set; }

        public Task<string?> ResolveCredentialAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string> GetAsync(string url, string? credential, CancellationToken ct) =>
            Task.FromResult(Body(url));

        public Task<GitHubReadResponse> GetConditionalAsync(string url, string? credential, string? etag, CancellationToken ct)
        {
            var body = Body(url);
            var tag = body.GetHashCode(StringComparison.Ordinal).ToString();
            if (etag != null) ConditionalReads++;
            return Task.FromResult(new GitHubReadResponse(etag == tag ? "" : body, tag, etag == tag));
        }

        private string Body(string url)
        {
            if (url.EndsWith("/pulls/718", StringComparison.Ordinal) || url.EndsWith("/pulls/719", StringComparison.Ordinal))
                return JsonSerializer.Serialize(new { number = url.EndsWith("719", StringComparison.Ordinal) ? 719 : 718,
                    @base = new { @ref = "master" }, head = new { sha = Head },
                    merged = Merged, merge_commit_sha = MergedSha, state = Closed ? "closed" : "open", draft = false });
            if (url.Contains("/reviews?"))
                return ReviewState == null ? "[]" : JsonSerializer.Serialize(new[] { new { id = 85L, state = ReviewState, commit_id = HeadSha,
                    user = new { login = "chatgpt-codex-connector[bot]", type = "Bot" }, body = "Reviewed this revision." } });
            if (url.Contains("/rules/branches/")) return Rules ?? throw new GitHubReadException("Forbidden", 403);
            if (url.EndsWith("/branches/master/protection/required_status_checks", StringComparison.Ordinal))
            {
                if (ProtectionError is int code) throw new GitHubReadException("Protection unavailable", code);
                return JsonSerializer.Serialize(new { checks = new[] { new { context = "build", app_id = RequiredApp } },
                    contexts = new[] { "build" } });
            }
            if (url.EndsWith("/branches/master", StringComparison.Ordinal))
                return """{"protection":{"required_status_checks":{"contexts":["build"]}}}""";
            if (url.Contains("/statuses?") && CommitStatus != null)
                return JsonSerializer.Serialize(new[] { new { context = "build", state = CommitStatus } });
            if (url.Contains("/check-runs?"))
                return JsonSerializer.Serialize(new { check_runs = new[] {
                    new { name = "optional", app = new { id = 5 }, status = "completed", conclusion = (string?)"failure" },
                    new { name = "build", app = new { id = 7 }, status = "completed", conclusion = (string?)"success" },
                    new { name = "build", app = new { id = 5 }, status = CheckResult == null ? "queued" : "completed", conclusion = CheckResult }
                } });
            return "[]";
        }
    }
}
