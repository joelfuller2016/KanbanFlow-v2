namespace KanbanFlow.Services.Files;

public static class FileViewerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the file viewer (KF-42): its options, the LibreOffice converter, one resolver per
    /// file source and <see cref="IFileViewerService"/>. Needs <c>TaskAttachmentStorage</c>,
    /// <c>ProjectDocAssetStorage</c>, <c>IMarkdownRenderer</c> and the database factory. A new
    /// source (KF-38 email attachments, KF-41 Google Drive and SharePoint) is one more
    /// <see cref="IFileSourceResolver"/> registration.
    /// </summary>
    public static IServiceCollection AddFileViewer(this IServiceCollection services, FileViewerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(options);
        services.AddSingleton<IOfficePdfConverter, LibreOfficePdfConverter>();
        services.AddSingleton<IFileSourceResolver, TaskAttachmentFileSourceResolver>();
        services.AddSingleton<IFileSourceResolver, DocAssetFileSourceResolver>();
        services.AddSingleton<IFileSourceResolver, MailAttachmentFileSourceResolver>();
        services.AddSingleton<IFileSourceResolver, ProjectFileSourceResolver>();
        services.AddSingleton<IFileViewerService, FileViewerService>();
        return services;
    }
}
