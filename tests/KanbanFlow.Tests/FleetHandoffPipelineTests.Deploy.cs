using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow.Tests;

public sealed partial class FleetHandoffPipelineTests
{
    private static readonly string MergeSha = new('a', 40);
    private static readonly string DeploySha = new('b', 40);

    private static async Task SeedMergedDeploymentAsync(SqliteFileTestFactory factory, int taskId)
    {
        await using var db = factory.CreateDbContext();
        var pipeline = await db.FleetCardPipelines.SingleAsync(p => p.TaskId == taskId);
        pipeline.GitHubPrState = "merged";
        pipeline.GitHubPrUrl = Packet(taskId).PrUrl;
        pipeline.MergeSha = MergeSha;
        db.FleetDeployments.Add(new FleetDeployment { TaskId = taskId, Sha = MergeSha,
            BuildId = "42", Environment = "PROD", Url = "https://hub.example/builds/42", Status = "succeeded" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task DeployCallbackFailsClosedAndRetriesShareOneAuditedReceipt()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        var token = Guid.NewGuid().ToString("N");
        var write = new FleetDeploymentWrite("staging", "42", DeploySha, "https://hub.example/build/42", "pending");
        var route = $"/api/fleet/cards/{taskId}/deploy";
        await using (var disabled = await StartAsync(factory, gitHubClient: new CompareClient("ahead")))
        using (var anonymous = Client(disabled))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await anonymous.PostAsJsonAsync(route, write)).StatusCode);
        }
        await using var app = await StartAsync(factory, token, new CompareClient("ahead"));
        using var client = Client(app);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(route, write)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(route, write)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/fleet/cards/999999/deploy", write)).StatusCode);
        await using (var empty = factory.CreateDbContext()) Assert.Empty(empty.FleetDeployments);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(route, write with { Sha = "abc1234" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(route, write with { Status = "typo" })).StatusCode);
        var created = await Task.WhenAll(client.PostAsJsonAsync(route, write), client.PostAsJsonAsync(route, write));
        Assert.All(created, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(route, write with { Status = "success" })).StatusCode);
        var replay = await client.PostAsJsonAsync(route, write);
        Assert.Equal("succeeded", (await replay.Content.ReadFromJsonAsync<FleetDeployment>())!.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(route, write with { Sha = MergeSha })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(route, write with { Status = "failed" })).StatusCode);
        await using var db = factory.CreateDbContext();
        Assert.Equal("STAGING", Assert.Single(db.FleetDeployments).Environment);
        Assert.Single(db.FleetCardEvents.Where(e => e.TaskId == taskId && e.Kind == FleetCardEventKinds.Deployed));
        Assert.Equal(2, await db.ActivityEvents.CountAsync(e => e.TaskId == taskId && e.EntityType == nameof(FleetDeployment)));
    }

    [Theory]
    [InlineData("ahead", true)]
    [InlineData("behind", false)]
    [InlineData("diverged", false)]
    public async Task DoneRequiresSuccessfulDeploymentContainingTheActualMerge(string comparison, bool contains)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        var token = Guid.NewGuid().ToString("N");
        var gitHub = new CompareClient(comparison);
        await using var app = await StartAsync(factory, token, gitHub);
        using var client = Client(app);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var receipt = new FleetDeploymentWrite("PROD", "81", DeploySha, "https://hub.example/builds/81", "succeeded");
        await using var db = factory.CreateDbContext();
        var pipe = new FleetCardPipeline { TaskId = taskId, ProjectId = projectId, Stage = FleetWorkQueueStages.Deploy,
            ReviewRecorded = true, ReviewVerdict = "approved", QaPassed = true, QaEnvironment = "TEST", DeployApproved = true };
        db.FleetCardPipelines.Add(pipe);
        db.FleetCardEvents.Add(new FleetCardEvent { TaskId = taskId, Actor = "runner", Kind = FleetCardEventKinds.PrOpened,
            Message = "PR opened", Detail = Packet(taskId).PrUrl });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/deploy", receipt)).StatusCode);
        Task Gate() => FleetHandoffPipelineGates.EnsureDoneAllowedAsync(db, taskId, default);
        await Assert.ThrowsAsync<ValidationException>(Gate);
        pipe.GitHubPrUrl = Packet(taskId).PrUrl;
        pipe.GitHubPrState = "merged";
        pipe.MergeSha = MergeSha;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ValidationException>(Gate);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/deploy",
            receipt with { BuildId = "82", Sha = MergeSha, Status = "failed" })).StatusCode);
        await Assert.ThrowsAsync<ValidationException>(Gate);
        using var scope = app.Services.CreateScope();
        var deployments = scope.ServiceProvider.GetRequiredService<FleetDeploymentStore>();
        await deployments.VerifyPendingAsync(taskId, default);
        await deployments.VerifyPendingAsync(taskId, default);
        Assert.Equal(1, gitHub.Comparisons);
        if (contains) await Gate();
        else await Assert.ThrowsAsync<ValidationException>(Gate);
        var settings = await client.PutAsJsonAsync($"/api/projects/{projectId}/fleet-queue/settings", new { mergedIsEnough = true });
        Assert.True((await settings.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mergedIsEnough").GetBoolean());
        pipe.DeployApproved = false;
        await db.SaveChangesAsync();
        await Gate();
        pipe.GitHubChecks = "pending";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ValidationException>(Gate);
        pipe.GitHubChecks = "pass";
        pipe.GitHubPrUrl = "https://github.com/example/unrelated/pull/123";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ValidationException>(Gate);
        pipe.GitHubPrUrl = Packet(taskId).PrUrl;
        pipe.QaPassed = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ValidationException>(Gate);
    }

    private sealed class CompareClient(string status) : IGitHubReadClient
    {
        public int Comparisons { get; private set; }
        public Task<string?> ResolveCredentialAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string> GetAsync(string url, string? credential, CancellationToken ct)
        {
            Assert.Contains($"/repos/joelfuller2016/kanbanflow-v2/compare/{MergeSha}...{DeploySha}?", url);
            Comparisons++;
            return Task.FromResult(JsonSerializer.Serialize(new { status, merge_base_commit = new { sha = MergeSha } }));
        }
    }
}
