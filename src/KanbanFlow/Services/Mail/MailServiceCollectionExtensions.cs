namespace KanbanFlow.Services.Mail;

/// <summary>Registers the mail services (KF-37). Program.cs and the component tests share this one list.</summary>
public static class MailServiceCollectionExtensions
{
    public static IServiceCollection AddMailServices(this IServiceCollection services, MailStorage storage, MailCredentialProtector protector,
        GoogleMailOptions google, MailSyncOptions syncOptions, MailAiOptions? aiOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(storage);
        services.AddSingleton(protector);
        services.AddSingleton(google);
        services.AddSingleton(syncOptions);
        services.AddSingleton(aiOptions ?? MailAiOptions.Default);
        services.AddSingleton<MailSyncLocks>();
        services.AddSingleton<MailHtmlSanitizer>();
        services.AddHttpClient(GoogleMailOptions.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(100);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("KanbanFlow/2.0");
        });
        services.AddSingleton<GoogleOAuthClient>();
        services.AddScoped<IMailAccountService, MailAccountService>();
        services.AddScoped<IMailImportService, MailImportService>();
        services.AddScoped<IMailQueryService, MailQueryService>();
        services.AddScoped<IMailLinkService, MailLinkService>();
        services.AddScoped<GmailSyncProvider>();
        services.AddScoped<GmailConnectionService>();
        services.AddScoped<IMailSyncService, MailSyncService>();
        services.AddScoped<IMailAiService, MailAiService>();
        return services;
    }
}
