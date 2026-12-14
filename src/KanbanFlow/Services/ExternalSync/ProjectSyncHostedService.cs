namespace KanbanFlow.Services.ExternalSync;

/// <summary>
/// Background hosted service that checks periodically for projects due for scheduled
/// external work-item synchronization (typically daily, every 24 hours).
/// </summary>
public sealed class ProjectSyncHostedService : BackgroundService
{
    private readonly IServiceScopeFactory scopeFactory;
    private readonly ProjectSyncOptions options;
    private readonly ILogger<ProjectSyncHostedService> logger;

    public ProjectSyncHostedService(
        IServiceScopeFactory scopeFactory,
        ProjectSyncOptions options,
        ILogger<ProjectSyncHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        this.scopeFactory = scopeFactory;
        this.options = options;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableBackgroundSchedule)
        {
            logger.LogInformation("[sync] Background project sync schedule disabled via configuration.");
            return;
        }

        try
        {
            if (options.EffectiveStartupDelay > TimeSpan.Zero)
                await Task.Delay(options.EffectiveStartupDelay, stoppingToken);

            await RunDueSyncPassAsync(stoppingToken);

            using var timer = new PeriodicTimer(options.EffectivePollInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunDueSyncPassAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    private async Task RunDueSyncPassAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var syncService = scope.ServiceProvider.GetRequiredService<IProjectSyncService>();
            await syncService.SyncDueProjectsAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[sync] Periodic due-project sync pass failed.");
        }
    }
}
