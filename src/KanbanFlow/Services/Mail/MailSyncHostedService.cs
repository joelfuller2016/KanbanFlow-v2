namespace KanbanFlow.Services.Mail;

/// <summary>
/// Background mail sync (KF-37): checks every minute for accounts that are due (every 15 minutes by
/// default), and checks again after 15 seconds while new mail keeps arriving, as job-email-tracker
/// did. Gmail push needs a public webhook, which this app does not have, so it polls. After each pass it matches the
/// people of stored emails whose match did not finish when they arrived (KF-39).
/// </summary>
public sealed class MailSyncHostedService(IServiceScopeFactory scopeFactory, MailSyncOptions options, ILogger<MailSyncHostedService> logger)
    : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.BackgroundEnabled)
        {
            logger.LogInformation("[mail] Background mail sync is turned off in configuration.");
            return;
        }
        try
        {
            if (options.StartupDelay > TimeSpan.Zero) await Task.Delay(options.StartupDelay, stoppingToken);
            // Accounts that just received mail are checked again after the burst interval, though not yet due.
            var active = new HashSet<int>();
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunPassAsync(active, stoppingToken);
                await Task.Delay(active.Count > 0 ? options.BurstInterval : Tick, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task<int> RunPassAsync(ISet<int> active, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var synced = await scope.ServiceProvider.GetRequiredService<IMailSyncService>().SyncDueAccountsAsync(active, ct);
            await MatchUnmatchedMailAsync(scope.ServiceProvider, ct);
            return synced;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[mail] Background mail sync pass failed.");
            active.Clear();
            return 0;
        }
    }

    /// <summary>
    /// The emails whose people were not matched when they arrived (KF-39), a batch after each pass, so a match that did not
    /// finish at import is not lost. A failure here is logged and the next pass tries again.
    /// </summary>
    private async Task MatchUnmatchedMailAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService<IMailDirectoryMatcher>() is not { } matcher) return;
        try
        {
            await matcher.MatchUnmatchedMailAsync(100, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[mail] Matching the people of stored mail did not finish; the next pass tries again.");
        }
    }
}
