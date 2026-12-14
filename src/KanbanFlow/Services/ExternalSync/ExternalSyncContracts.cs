using KanbanFlow.Models;

namespace KanbanFlow.Services.ExternalSync;

/// <summary>Reference to a file or inline image discovered on a remote work item or comment.</summary>
public sealed record RemoteAttachmentRef(
    string ExternalAttachmentId,
    string SourceUrl,
    string FileName,
    string? ContentType,
    long? SizeBytes,
    bool IsInline,
    string? Comment = null);

/// <summary>Typed relationship from a remote work item to another remote work item.</summary>
public sealed record RemoteRelatedLink(
    string RelationshipLabel,
    int TargetWorkItemId,
    string TargetUrl,
    string? Comment = null);

/// <summary>Discussion comment pulled from a remote work item.</summary>
public sealed record RemoteComment(
    long ExternalCommentId,
    string Author,
    DateTime CreatedAtUtc,
    string BodyMarkdown,
    string? BodyHtml = null);

/// <summary>Revision history entry pulled from a remote work item update stream.</summary>
public sealed record RemoteHistoryEntry(
    int Revision,
    string EntityKey,
    string Actor,
    DateTime ChangedAtUtc,
    string Message,
    string? BeforeJson = null,
    string? AfterJson = null);

/// <summary>Rich extended metadata and raw HTML sections pulled for a remote work item.</summary>
public sealed record RemoteWorkItemMetadata(
    string? Reason = null,
    string? Severity = null,
    string? BoardColumn = null,
    string? CreatedBy = null,
    DateTime? CreatedAtUtc = null,
    string? ChangedBy = null,
    string? ActivatedBy = null,
    DateTime? ActivatedAtUtc = null,
    string? RawDescriptionHtml = null,
    string? RawReproStepsHtml = null,
    string? RawSystemInfoHtml = null,
    string? RawAcceptanceCriteriaHtml = null);

/// <summary>Streaming attachment download result owning its underlying HTTP response scope.</summary>
public sealed class DownloadedAttachmentContent : IAsyncDisposable
{
    private readonly IDisposable? owner;

    public DownloadedAttachmentContent(
        Stream content,
        string? contentType,
        string? fileName,
        IDisposable? owner = null)
    {
        Content = content;
        ContentType = contentType;
        FileName = fileName;
        this.owner = owner;
    }

    public Stream Content { get; }
    public string? ContentType { get; }
    public string? FileName { get; }

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync().ConfigureAwait(false);
        owner?.Dispose();
    }
}

/// <summary>Normalized work item fetched from an external issue or board provider.</summary>
public sealed record RemoteWorkItem(
    ExternalProvider Provider,
    int ExternalNumber,
    string ExternalNodeId,
    string RepositoryExternalId,
    string RepositoryOwner,
    string RepositoryName,
    string Title,
    string? Description,
    string? WorkItemType,
    string RemoteState,
    WorkStatus MappedStatus,
    TaskPriority MappedPriority,
    string? Assignee,
    string? AreaPath,
    string? IterationPath,
    string? Tags,
    string WebUrl,
    DateTime? ChangedAtUtc,
    bool MatchesQuery = true,
    RemoteWorkItemMetadata? Metadata = null,
    IReadOnlyList<RemoteAttachmentRef>? Attachments = null,
    IReadOnlyList<RemoteRelatedLink>? RelatedLinks = null,
    IReadOnlyList<RemoteComment>? Comments = null,
    IReadOnlyList<RemoteHistoryEntry>? History = null);

/// <summary>Structured summary produced by a manual or scheduled project sync run.</summary>
public sealed record ProjectSyncResult(
    int ProjectId,
    ProjectSyncProvider Provider,
    ProjectSyncDirection Direction,
    bool Succeeded,
    int Created,
    int Updated,
    int Unchanged,
    int LocalOnlyUntouched,
    int Pushed,
    string Summary,
    DateTime SyncedAtUtc,
    string? Error = null,
    int AttachmentsSynced = 0,
    int CommentsSynced = 0,
    int HistoryEventsSynced = 0);

/// <summary>Provider-specific reader that fetches remote work items without mutating local storage.</summary>
public interface IExternalTrackerClient
{
    ProjectSyncProvider Provider { get; }

    Task<IReadOnlyList<RemoteWorkItem>> FetchWorkItemsAsync(
        Project project,
        IReadOnlyCollection<int> trackedExternalNumbers,
        CancellationToken ct);

    Task<DownloadedAttachmentContent?> DownloadAttachmentAsync(
        Project project,
        RemoteAttachmentRef attachment,
        CancellationToken ct) =>
        Task.FromResult<DownloadedAttachmentContent?>(null);
}

/// <summary>Coordinates pulling remote tracker items into KanbanFlow while isolating local-only tasks.</summary>
public interface IProjectSyncService
{
    Task<ProjectSyncResult> SyncProjectAsync(int projectId, string actor = "sync", CancellationToken ct = default);

    Task<int> SyncDueProjectsAsync(CancellationToken ct = default);
}

/// <summary>Controls the background daily scheduler polling interval and startup delay.</summary>
public sealed record ProjectSyncOptions(
    bool EnableBackgroundSchedule = true,
    TimeSpan? PollInterval = null,
    TimeSpan? StartupDelay = null)
{
    public TimeSpan EffectivePollInterval => PollInterval ?? TimeSpan.FromMinutes(15);
    public TimeSpan EffectiveStartupDelay => StartupDelay ?? TimeSpan.FromSeconds(30);
}
