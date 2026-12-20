namespace KanbanFlow.Services.Mail;

/// <summary>Registers the mail services (KF-37, KF-43). Program.cs and the component tests share this one list.</summary>
public static class MailServiceCollectionExtensions
{
    public static IServiceCollection AddMailServices(this IServiceCollection services, MailStorage storage, MailCredentialProtector protector,
        GoogleMailOptions google, MicrosoftMailOptions microsoft, MailSyncOptions syncOptions, MailAiOptions? aiOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(storage);
        services.AddSingleton(protector);
        services.AddSingleton(google);
        services.AddSingleton(microsoft);
        services.AddSingleton(syncOptions);
        services.AddSingleton(aiOptions ?? MailAiOptions.Default);
        services.AddSingleton<MailSyncLocks>();
        services.AddSingleton<MailHtmlSanitizer>();
        foreach (var name in new[] { GoogleMailOptions.HttpClientName, MicrosoftMailOptions.HttpClientName })
        {
            services.AddHttpClient(name, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(100);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("KanbanFlow/2.0");
            });
        }
        services.AddSingleton<GoogleOAuthClient>();
        services.AddSingleton<MicrosoftOAuthClient>();
        services.AddSingleton<IImapMailClientFactory, MailKitImapMailClientFactory>();
        // KF-39: the people and companies directory built from the mail.
        services.AddSingleton<MailDirectoryRunLock>();
        services.AddScoped<IMailDirectoryMatcher, MailDirectoryMatcher>();
        services.AddScoped<IMailDirectoryService, MailDirectoryService>();
        services.AddScoped<IMailAccountService, MailAccountService>();
        services.AddScoped<IMailImportService, MailImportService>();
        services.AddScoped<IMailQueryService, MailQueryService>();
        services.AddScoped<IMailLinkService, MailLinkService>();
        // One sync provider per kind of account; MailSyncService picks by the account's provider.
        services.AddScoped<IMailSyncProvider, GmailSyncProvider>();
        services.AddScoped<IMailSyncProvider, MicrosoftSyncProvider>();
        services.AddScoped<IMailSyncProvider, ImapSyncProvider>();
        services.AddScoped<GmailConnectionService>();
        services.AddScoped<MicrosoftConnectionService>();
        services.AddScoped<ImapConnectionService>();
        services.AddScoped<IMailSyncService, MailSyncService>();
        services.AddScoped<IMailAiService, MailAiService>();
        return services;
    }
}
