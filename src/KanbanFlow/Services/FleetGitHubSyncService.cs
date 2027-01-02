using KanbanFlow.Data;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>Reflects allowlisted GitHub PRs on the cards that track them.</summary>
public sealed class FleetGitHubSyncService(IServiceScopeFactory scopes, IDbContextFactory<AppDbContext> factory,
    GitHubReadCache cache, FleetWorkerOptions options, TimeProvider clock, ILogger<FleetGitHubSyncService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PollAsync(stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Fleet GitHub poll failed ({ErrorType}).", ex.GetType().Name);
            }
            await Task.Delay(options.GitHubCardPollInterval, clock, stoppingToken);
        }
    }

    internal async Task PollAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var linked = await FleetPullLink.Links(db).ToListAsync(ct);
        var cards = linked.Select(c => (c.TaskId, Link: FleetPullLink.TryParse(c.Url, out var link) ? link : null))
            .Where(c => c.Link != null).GroupBy(c => c.Link!);
        foreach (var group in cards)
        {
            GitHubFleetPull facts;
            try { facts = await cache.ReadFleetPullAsync(group.Key, ct); }
            catch (GitHubReadException ex) when (ex.RateLimited || ex.RetryAfter > TimeSpan.Zero)
            {
                logger.LogWarning("Fleet GitHub polling paused by the GitHub rate limit.");
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogInformation("Fleet GitHub read for {Repo} PR {Number} unavailable ({ErrorType}).",
                    group.Key.Repo, group.Key.Number, ex.GetType().Name);
                continue;
            }
            foreach (var (taskId, _) in group)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var pipeline = scope.ServiceProvider.GetRequiredService<FleetHandoffPipelineService>();
                    var deployments = scope.ServiceProvider.GetRequiredService<FleetDeploymentStore>();
                    await pipeline.ReconcileGitHubAsync(taskId, group.Key, facts, deployments, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Fleet GitHub reconciliation for card {TaskId} will retry ({ErrorType}).", taskId, ex.GetType().Name);
                }
            }
        }
    }
}
