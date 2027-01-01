using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetDeploymentWrite(string? Environment, string? BuildId, string? Sha, string? Url, string? Status);

public sealed class DeploymentConflictException(string message) : Exception(message);

public sealed class FleetDeploymentStore(IDbContextFactory<AppDbContext> factory, TimeProvider clock, GitHubReadCache gitHub)
{
    private const string Actor = "deploy-callback";

    public async Task<FleetDeployment> RecordAsync(int taskId, FleetDeploymentWrite request, CancellationToken ct)
    {
        var environment = FleetCoordination.RequireText(request.Environment, "environment", 80).ToUpperInvariant();
        var buildId = FleetCoordination.RequireText(request.BuildId, "buildId", 200);
        var sha = FleetCoordination.RequireText(request.Sha, "sha", 40).ToLowerInvariant();
        if (sha.Length != 40 || !sha.All(char.IsAsciiHexDigit))
            throw new ValidationException("sha must be a full 40-character Git commit SHA.");
        var url = FleetCoordination.RequireText(request.Url, "url", 2048);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("https" or "http")
            || string.IsNullOrEmpty(parsed.Host) || !string.IsNullOrEmpty(parsed.UserInfo))
            throw new ValidationException("url must be an HTTP or HTTPS build link without credentials.");
        var status = request.Status?.Trim().ToLowerInvariant() switch
        {
            "pending" or "in_progress" => "pending",
            "success" or "succeeded" => "succeeded",
            "failure" or "failed" => "failed",
            _ => throw new ValidationException("status must be pending, succeeded, or failed.")
        };

        await using var db = await factory.CreateDbContextAsync(ct);
        // Reserve the SQLite writer before checking the receipt so concurrent retries share a row.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        if (!await db.FleetCardPipelines.AnyAsync(p => p.TaskId == taskId, ct))
            throw new ValidationException("A deploy callback requires a Fleet pipeline card.");
        var receipt = await db.FleetDeployments.SingleOrDefaultAsync(d =>
            d.TaskId == taskId && d.Environment == environment && d.BuildId == buildId, ct);
        if (receipt is null)
        {
            receipt = new FleetDeployment { TaskId = taskId, Environment = environment, BuildId = buildId,
                Sha = sha, Url = url, Status = status, ReceivedAt = clock.GetUtcNow().UtcDateTime };
            db.FleetDeployments.Add(receipt);
        }
        else
        {
            if (receipt.Sha != sha || receipt.Url != url)
                throw new DeploymentConflictException("This build ID already identifies a different deployment.");
            if (receipt.Status != "pending" && status != "pending" && receipt.Status != status)
                throw new DeploymentConflictException("This build already has a different terminal status.");
            if (receipt.Status == "pending" && status != "pending")
            {
                receipt.Status = status;
                receipt.ReceivedAt = clock.GetUtcNow().UtcDateTime;
            }
        }
        if (db.ChangeTracker.HasChanges())
        {
            if (receipt.Status == "succeeded")
                db.FleetCardEvents.Add(new FleetCardEvent
                {
                    TaskId = taskId, Kind = FleetCardEventKinds.Deployed, Actor = Actor,
                    Message = $"Build {buildId} deployed {sha} to {environment}.",
                    Detail = url, CreatedAt = receipt.ReceivedAt
                });
            await db.SaveChangesWithAuditAsync(Actor, ct);
        }
        await transaction.CommitAsync(ct);
        return receipt;
    }

    /// <summary>Resolve immutable commit ancestry outside the board's write transaction. The next poll retries unavailable reads.</summary>
    internal async Task VerifyPendingAsync(int taskId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var pipeline = await (from p in db.FleetCardPipelines.AsNoTracking()
                              join project in db.Projects on p.ProjectId equals project.Id
                              where p.TaskId == taskId && !project.FleetMergedIsEnough
                              select p).SingleOrDefaultAsync(ct);
        if (pipeline?.MergeSha is not { } merge || pipeline.GitHubPrState != "merged"
            || !FleetPullLink.TryParse(pipeline.GitHubPrUrl, out var link)) return;
        var receipts = await db.FleetDeployments.Where(d => d.TaskId == taskId && d.Status == "succeeded").ToListAsync(ct);
        if (receipts.Any(d => d.Sha == merge || (d.ComparedMergeSha == merge && d.ContainsMerge))) return;
        foreach (var receipt in receipts.Where(d => d.ComparedMergeSha != merge))
        {
            try
            {
                receipt.ContainsMerge = await gitHub.ContainsMergeAsync(link.Owner, link.Repo, merge, receipt.Sha, ct);
            }
            catch (GitHubReadException ex) when (ex.StatusCode == 404)
            {
                // A build can precede replication or refer to an unrelated repo. Check the other receipts.
                continue;
            }
            receipt.ComparedMergeSha = merge;
            await db.SaveChangesWithAuditAsync("github-sync", ct);
            if (receipt.ContainsMerge) return;
        }
    }
}
