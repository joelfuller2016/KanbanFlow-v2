namespace KanbanFlow.Services.Mail;

/// <summary>
/// Background AI reading of mail (KF-40): every 30 seconds it reads a small batch of waiting emails,
/// newest first. When the model is unreachable it waits five minutes before trying again.
/// </summary>
public sealed class MailAiHostedService(IServiceScopeFactory scopeFactory, MailAiOptions options, ILogger<MailAiHostedService> logger)
    : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProviderBackoff = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("[mail-ai] AI reading of mail is turned off in configuration.");
            return;
        }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var wait = Tick;
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var result = await scope.ServiceProvider.GetRequiredService<IMailAiService>().ReadPendingAsync(null, stoppingToken);
                    if (result.ProviderUnavailable)
                    {
                        logger.LogInformation("[mail-ai] The AI model is unreachable; trying again in {Minutes} minutes.", ProviderBackoff.TotalMinutes);
                        wait = ProviderBackoff;
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[mail-ai] Background AI reading pass failed.");
                }
                await Task.Delay(wait, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
