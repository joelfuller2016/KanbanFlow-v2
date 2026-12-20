namespace KanbanFlow.Services.Files;

/// <summary>
/// Names of the places a viewed file can come from. Each has one <see cref="IFileSourceResolver"/>.
/// KF-38 adds email attachments, and KF-41 adds Google Drive and SharePoint, by registering a
/// resolver for a new kind; nothing else in the viewer changes.
/// </summary>
public static class FileSourceKinds
{
    public const string TaskAttachment = "TaskAttachment";
    public const string DocAsset = "DocAsset";

    /// <summary>An attachment of a stored email (KF-38); <see cref="FileViewerSource.Id"/> is its id.</summary>
    public const string MailAttachment = "MailAttachment";

    /// <summary>A file of a project's Files workspace (KF-41): <see cref="FileViewerSource.ProjectId"/> and its file id.</summary>
    public const string ProjectFile = "ProjectFile";
}

/// <summary>
/// Identifies one file for the viewer. <see cref="Id"/> is the attachment id for a task
/// attachment; <see cref="ProjectId"/> and <see cref="Path"/> locate a docs asset. <see cref="Key"/>
/// is free for providers whose ids are strings (a Drive file id, a SharePoint drive item).
/// </summary>
public sealed record FileViewerSource(string Kind, int? Id = null, int? ProjectId = null, string? Path = null, string? Key = null)
{
    public static FileViewerSource Attachment(int attachmentId) => new(FileSourceKinds.TaskAttachment, Id: attachmentId);

    public static FileViewerSource DocAsset(int projectId, string relativePath) =>
        new(FileSourceKinds.DocAsset, ProjectId: projectId, Path: relativePath);

    public static FileViewerSource MailAttachment(int attachmentId) => new(FileSourceKinds.MailAttachment, Id: attachmentId);

    public static FileViewerSource ProjectFile(int projectId, int fileId) => new(FileSourceKinds.ProjectFile, Id: fileId, ProjectId: projectId);
}

/// <summary>
/// What a resolver knows about a file. URLs are same-origin paths the browser fetches; the bytes
/// never pass through Blazor's JS interop. <see cref="LocalPath"/> is set when the file is on this
/// server's disk, which Markdown rendering and PDF conversion need. Providers that host their own
/// preview page (KF-41) set <see cref="ProviderPreviewUrl"/>, or <see cref="ProviderPdfUrl"/> for a
/// same-origin PDF export.
/// </summary>
public sealed record ResolvedFile(
    FileViewerSource Source,
    string FileName,
    string ContentType,
    long SizeBytes,
    string ContentUrl,
    string DownloadUrl,
    string? OpenUrl,
    string? PdfUrl,
    string? LocalPath,
    string? ProviderPreviewUrl = null,
    string? ProviderPdfUrl = null);

/// <summary>Finds one kind of file source. Register one per <see cref="FileSourceKinds"/> value.</summary>
public interface IFileSourceResolver
{
    /// <summary>The <see cref="FileViewerSource.Kind"/> this resolver handles.</summary>
    string Kind { get; }

    /// <summary>Resolves the file, or throws <see cref="FileViewerSourceNotFoundException"/> or <see cref="ValidationException"/>.</summary>
    Task<ResolvedFile> ResolveAsync(FileViewerSource source, CancellationToken ct = default);
}

/// <summary>
/// The viewer contract returned by REST (<c>GET /api/attachments/{id}/viewer</c>) and MCP
/// (<c>get_file_viewer</c>). <see cref="Viewer"/> is a <see cref="FileViewerKind"/> name.
/// </summary>
public sealed record FileViewerDescriptor(
    FileViewerSource Source,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Viewer,
    string? Language,
    string? Library,
    bool LargeFile,
    long LargeFileWarningBytes,
    string ContentUrl,
    string DownloadUrl,
    string? OpenUrl,
    string? PdfUrl,
    bool? ConversionAvailable,
    string? PreviewUrl,
    string? Message)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public FileViewerKind Kind => Enum.Parse<FileViewerKind>(Viewer);
}

/// <summary>One viewer, the extensions it opens and the library behind it.</summary>
public sealed record FileViewerKindInfo(string Viewer, IReadOnlyList<string> Extensions, string? Library, string Description);

/// <summary>Whether this server can turn presentations into PDFs, and with what.</summary>
public sealed record OfficeConversionInfo(bool Available, string Converter, string? ExecutablePath, IReadOnlyList<string> Extensions, string Message);

/// <summary>What this server's file viewer can open (<c>GET /api/file-viewer</c>, <c>get_file_viewer_capabilities</c>).</summary>
public sealed record FileViewerCapabilities(
    IReadOnlyList<FileViewerKindInfo> Viewers,
    IReadOnlyList<FileViewerLibrary> Libraries,
    long LargeFileWarningBytes,
    OfficeConversionInfo OfficeConversion,
    IReadOnlyList<string> Sources);

/// <summary>
/// A file in PDF form: the file itself for a PDF, or a cached LibreOffice conversion. <see cref="PdfUrl"/> is the
/// same-origin route that shows it inline.
/// </summary>
public sealed record FileViewerPdf(string LocalPath, string FileName, long SizeBytes, bool Converted, bool FromCache, string PdfUrl);

/// <summary>What the viewer, REST and MCP say about storage errors that the viewer's own exceptions do not describe.</summary>
public static class FileViewerMessages
{
    /// <summary>A file removed from storage after it was found.</summary>
    public const string MissingFile = "The file is missing from storage.";

    /// <summary>A file this server could not read, for example a locked file or one it may not open.</summary>
    public const string UnreadableFile = "The server could not read the file from storage.";
}

/// <summary>The viewed file, attachment or docs asset, does not exist.</summary>
public sealed class FileViewerSourceNotFoundException(string message) : Exception(message);

/// <summary>No PDF converter (LibreOffice <c>soffice</c>) was found on this server.</summary>
public sealed class OfficeConversionUnavailableException(string message) : Exception(message);

/// <summary>LibreOffice did not start, did not produce a PDF or took too long, or the conversion's files could not be read or written.</summary>
public sealed class OfficeConversionFailedException(string message, Exception? innerException = null) : Exception(message, innerException);
