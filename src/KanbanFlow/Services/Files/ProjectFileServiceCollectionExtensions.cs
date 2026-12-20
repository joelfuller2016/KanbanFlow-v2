namespace KanbanFlow.Services.Files;

/// <summary>Registers the Files workspace (KF-41). It uses the mail services, so <c>AddMailServices</c> comes first.</summary>
public static class ProjectFileServiceCollectionExtensions
{
    public static IServiceCollection AddProjectFileServices(this IServiceCollection services, ProjectFileStorage storage)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(storage);
        // A copy of up to 100 MB to or from Drive or SharePoint takes longer than the mail calls' 100 seconds on a slow link.
        services.AddHttpClient(ProjectFileService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("KanbanFlow/2.0");
        });
        services.AddScoped<IProjectFileService, ProjectFileService>();
        return services;
    }
}
