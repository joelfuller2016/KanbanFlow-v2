namespace KanbanFlow.Services.Files;

/// <summary>Registers the Files workspace (KF-41). It uses the mail services, so <c>AddMailServices</c> comes first.</summary>
public static class ProjectFileServiceCollectionExtensions
{
    public static IServiceCollection AddProjectFileServices(this IServiceCollection services, ProjectFileStorage storage)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(storage);
        services.AddScoped<IProjectFileService, ProjectFileService>();
        return services;
    }
}
