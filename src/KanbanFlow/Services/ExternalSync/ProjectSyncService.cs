using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.ExternalSync;

/// <summary>
/// Synchronizes external tracker items (Azure DevOps / GitHub) into a project's Kanban board while
/// strictly preserving locally created tasks and never writing back to remote trackers.
/// </summary>
public sealed partial class ProjectSyncService : IProjectSyncService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> ProjectLocks = new();
    private static readonly Regex PlaceholderAttachmentRegex = new(
        @"ado-att://([0-9a-fA-F-]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IDbContextFactory<AppDbContext> dbFactory;
    private readonly IReadOnlyDictionary<ProjectSyncProvider, IExternalTrackerClient> clients;
    private readonly TaskAttachmentStorage attachmentStorage;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<ProjectSyncService> logger;

    public ProjectSyncService(
        IDbContextFactory<AppDbContext> dbFactory,
        IEnumerable<IExternalTrackerClient> trackerClients,
        TaskAttachmentStorage attachmentStorage,
        TimeProvider timeProvider,
        ILogger<ProjectSyncService> logger)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(trackerClients);
        ArgumentNullException.ThrowIfNull(attachmentStorage);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        this.dbFactory = dbFactory;
        this.clients = trackerClients.ToDictionary(c => c.Provider);
        this.attachmentStorage = attachmentStorage;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    public async Task<ProjectSyncResult> SyncProjectAsync(
        int projectId,
        string actor = "sync",
        CancellationToken ct = default)
    {
        var gate = ProjectLocks.GetOrAdd(projectId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SyncProjectCoreAsync(projectId, actor, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ProjectSyncResult> SyncProjectCoreAsync(
        int projectId,
        string actor,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var normalizedActor = string.IsNullOrWhiteSpace(actor) ? "sync" : actor.Trim();

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var project = await db.Projects
            .Include(p => p.Features)
                .ThenInclude(f => f.Tasks)
                    .ThenInclude(t => t.ExternalLinks)
            .Include(p => p.Features)
                .ThenInclude(f => f.Tasks)
                    .ThenInclude(t => t.Attachments)
            .Include(p => p.Features)
                .ThenInclude(f => f.Tasks)
                    .ThenInclude(t => t.Comments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(p => p.Id == projectId, ct).ConfigureAwait(false)
            ?? throw new ProjectNotFoundException(projectId);

        if (project.SyncProvider == ProjectSyncProvider.None)
            throw new ValidationException("Configure a sync provider (Azure DevOps or GitHub) in Project Settings before syncing.");

        if (!clients.TryGetValue(project.SyncProvider, out var client))
            throw new ValidationException($"Sync provider '{project.SyncProvider}' is not registered.");

        var externalProvider = ToExternalProvider(project.SyncProvider);
        var allTasks = project.Features.SelectMany(f => f.Tasks).ToList();

        var syncedByNumber = new Dictionary<int, (TaskItem Task, ExternalWorkItemLink Link)>();
        var localOnlyCount = 0;

        foreach (var task in allTasks)
        {
            var activeLink = task.ExternalLinks
                .Where(l => l.Provider == externalProvider && l.Kind == ExternalLinkKind.Issue && l.State == ExternalLinkState.Active && l.ExternalNumber is > 0)
                .OrderBy(l => l.Id)
                .FirstOrDefault();

            if (activeLink is null)
            {
                localOnlyCount++;
            }
            else
            {
                syncedByNumber[activeLink.ExternalNumber!.Value] = (task, activeLink);
            }
        }

        try
        {
            var remoteItems = await client.FetchWorkItemsAsync(project, syncedByNumber.Keys, ct).ConfigureAwait(false);

            var maxFeatureSortOrder = project.Features.Count > 0 ? project.Features.Max(f => f.SortOrder) : 0;
            var maxTaskSortByFeature = new Dictionary<int, double>();
            foreach (var f in project.Features)
                maxTaskSortByFeature[f.Id] = f.Tasks.Count > 0 ? f.Tasks.Max(t => t.SortOrder) : 0.0;

            var created = 0;
            var updatedTaskIds = new HashSet<int>();
            var syncedPairs = new List<(TaskItem Task, RemoteWorkItem Remote, bool IsNew)>(remoteItems.Count);
            var needsTaskIdFlush = false;

            // Phase 1: Create or update core task fields & area features.
            foreach (var remote in remoteItems)
            {
                if (syncedByNumber.TryGetValue(remote.ExternalNumber, out var existing))
                {
                    var coreChanged = ApplyRemoteCoreUpdate(
                        db,
                        project,
                        existing.Task,
                        existing.Link,
                        remote,
                        ref maxFeatureSortOrder,
                        now);

                    if (coreChanged && existing.Task.Id > 0)
                        updatedTaskIds.Add(existing.Task.Id);

                    if (existing.Task.Id == 0)
                        needsTaskIdFlush = true;

                    syncedPairs.Add((existing.Task, remote, IsNew: false));
                }
                else if (remote.MatchesQuery)
                {
                    var targetFeature = ResolveOrCreateAreaFeature(
                        db,
                        project,
                        remote.AreaPath,
                        ref maxFeatureSortOrder,
                        now);

                    double nextSortOrder;
                    if (targetFeature.Id > 0)
                    {
                        var currentMax = maxTaskSortByFeature.GetValueOrDefault(targetFeature.Id, 0.0);
                        nextSortOrder = currentMax + 1.0;
                        maxTaskSortByFeature[targetFeature.Id] = nextSortOrder;
                    }
                    else
                    {
                        nextSortOrder = targetFeature.Tasks.Count > 0
                            ? targetFeature.Tasks.Max(t => t.SortOrder) + 1.0
                            : 1.0;
                    }

                    var task = new TaskItem
                    {
                        Feature = targetFeature,
                        Name = remote.Title.Trim(),
                        Description = remote.Description,
                        Status = remote.MappedStatus,
                        Priority = remote.MappedPriority,
                        Assignee = remote.Assignee,
                        SortOrder = nextSortOrder,
                        CreatedAt = now,
                        UpdatedAt = now,
                        CompletedAt = remote.MappedStatus == WorkStatus.Done ? now : null
                    };

                    var link = new ExternalWorkItemLink
                    {
                        Task = task,
                        Provider = remote.Provider,
                        State = ExternalLinkState.Active,
                        RepositoryExternalId = remote.RepositoryExternalId,
                        RepositoryOwner = remote.RepositoryOwner,
                        RepositoryName = remote.RepositoryName,
                        ExternalNodeId = remote.ExternalNodeId,
                        ExternalNumber = remote.ExternalNumber,
                        Url = remote.WebUrl,
                        CreatedAt = now,
                        UpdatedAt = now
                    };

                    targetFeature.Tasks.Add(task);
                    task.ExternalLinks.Add(link);
                    db.Tasks.Add(task);
                    db.ExternalWorkItemLinks.Add(link);
                    created++;
                    needsTaskIdFlush = true;
                    syncedPairs.Add((task, remote, IsNew: true));
                }
            }

            if (needsTaskIdFlush)
                await db.SaveChangesWithAuditAsync(normalizedActor, ct).ConfigureAwait(false);

            // Phase 2: Download attachments & inline images locally to disk and persist TaskAttachment rows for real IDs.
            var attachmentsSynced = 0;
            var attachmentMapsByTaskId = new Dictionary<int, Dictionary<string, TaskAttachment>>();
            var needsAttachmentFlush = false;

            foreach (var (task, remote, isNew) in syncedPairs)
            {
                var map = new Dictionary<string, TaskAttachment>(StringComparer.OrdinalIgnoreCase);
                foreach (var existingAtt in task.Attachments)
                    map[existingAtt.ExternalAttachmentId] = existingAtt;

                attachmentMapsByTaskId[task.Id] = map;

                if (remote.Attachments is not { Count: > 0 })
                    continue;

                foreach (var attRef in remote.Attachments)
                {
                    map.TryGetValue(attRef.ExternalAttachmentId, out var existingAtt);
                    var hasLocalFile = existingAtt is not null
                        && attachmentStorage.TryResolveExistingFile(existingAtt.RelativePath, out _);

                    var sizeMismatch = existingAtt is not null
                        && attRef.SizeBytes is > 0
                        && existingAtt.SizeBytes != attRef.SizeBytes.Value;

                    if (existingAtt is not null && hasLocalFile && !sizeMismatch)
                    {
                        // Explicit attachment wins over inline-only flag if both exist.
                        if (existingAtt.IsInline && !attRef.IsInline)
                        {
                            existingAtt.IsInline = false;
                            if (!string.IsNullOrWhiteSpace(attRef.Comment))
                                existingAtt.Comment = attRef.Comment;
                        }
                        continue;
                    }

                    try
                    {
                        await using var downloaded = await client.DownloadAttachmentAsync(project, attRef, ct).ConfigureAwait(false);
                        if (downloaded is null)
                            continue;

                        var (relPath, actualSize) = await attachmentStorage.SaveAsync(
                            task.Id, attRef.ExternalAttachmentId, attRef.FileName, downloaded.Content, ct).ConfigureAwait(false);

                        var contentType = TaskAttachmentStorage.GuessContentType(
                            attRef.FileName,
                            downloaded.ContentType ?? attRef.ContentType);

                        if (existingAtt is null)
                        {
                            existingAtt = new TaskAttachment
                            {
                                TaskItemId = task.Id,
                                ExternalAttachmentId = attRef.ExternalAttachmentId,
                                SourceUrl = attRef.SourceUrl,
                                FileName = attRef.FileName,
                                ContentType = contentType,
                                SizeBytes = actualSize,
                                RelativePath = relPath,
                                IsInline = attRef.IsInline,
                                Comment = attRef.Comment,
                                CreatedAt = now
                            };
                            task.Attachments.Add(existingAtt);
                            db.TaskAttachments.Add(existingAtt);
                            map[attRef.ExternalAttachmentId] = existingAtt;
                            needsAttachmentFlush = true;
                        }
                        else
                        {
                            existingAtt.SourceUrl = attRef.SourceUrl;
                            existingAtt.FileName = attRef.FileName;
                            existingAtt.ContentType = contentType;
                            existingAtt.SizeBytes = actualSize;
                            existingAtt.RelativePath = relPath;
                            existingAtt.IsInline = existingAtt.IsInline && attRef.IsInline;
                            existingAtt.Comment = attRef.Comment ?? existingAtt.Comment;
                        }

                        attachmentsSynced++;
                        if (!isNew)
                            updatedTaskIds.Add(task.Id);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Skipping attachment download failure on task #{TaskId} ({AttachmentId} / {FileName})",
                            task.Id, attRef.ExternalAttachmentId, attRef.FileName);
                    }
                }
            }

            if (needsAttachmentFlush)
                await db.SaveChangesWithAuditAsync(normalizedActor, ct).ConfigureAwait(false);

            // Phase 3: Rewrite descriptions & comments with local /api/attachments/{id} URLs and append revision history.
            var syncedTaskIds = syncedPairs.Select(p => p.Task.Id).Where(id => id > 0).Distinct().ToList();
            var existingHistoryKeys = syncedTaskIds.Count > 0
                ? (await db.ActivityEvents
                    .Where(e => e.TaskId != null && syncedTaskIds.Contains(e.TaskId.Value) && e.EntityKey != null)
                    .Select(e => e.EntityKey!)
                    .ToListAsync(ct).ConfigureAwait(false))
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

            var adoOrgUrl = project.SyncProvider == ProjectSyncProvider.AzureDevOps
                ? TryNormalizeAdoOrgUrl(project.SyncOrganization)
                : null;

            var commentsSynced = 0;
            var historyEventsSynced = 0;
            var pendingHistoryEvents = new List<ActivityEvent>();

            foreach (var (task, remote, isNew) in syncedPairs)
            {
                var attMap = attachmentMapsByTaskId.GetValueOrDefault(task.Id);

                string ResolveAttachmentUrl(string? guid, string fallbackUrl)
                {
                    if (!string.IsNullOrWhiteSpace(guid)
                        && attMap is not null
                        && attMap.TryGetValue(guid, out var localAtt)
                        && localAtt.Id > 0)
                    {
                        return $"/api/attachments/{localAtt.Id}";
                    }
                    return fallbackUrl;
                }

                string? nextDescription;
                if (remote.Provider == ExternalProvider.AzureDevOps && remote.Metadata is not null)
                {
                    nextDescription = AzureDevOpsTrackerClient.BuildFullTicketMarkdown(
                        id: remote.ExternalNumber,
                        workItemType: remote.WorkItemType,
                        remoteState: remote.RemoteState,
                        areaPath: remote.AreaPath,
                        iterationPath: remote.IterationPath,
                        tags: remote.Tags,
                        webUrl: remote.WebUrl,
                        metadata: remote.Metadata,
                        relatedLinks: remote.RelatedLinks,
                        resolveImageUrl: ResolveAttachmentUrl,
                        orgRootUrl: adoOrgUrl);
                }
                else
                {
                    nextDescription = ReplaceAttachmentPlaceholders(remote.Description, attMap);
                }

                if (!string.Equals(task.Description, nextDescription, StringComparison.Ordinal))
                {
                    task.Description = nextDescription;
                    task.UpdatedAt = now;
                    if (!isNew)
                        updatedTaskIds.Add(task.Id);
                }

                if (remote.Comments is { Count: > 0 })
                {
                    foreach (var rc in remote.Comments)
                    {
                        var marker = $"<!-- ado-comment:{rc.ExternalCommentId} -->";
                        var renderedBody = !string.IsNullOrWhiteSpace(rc.BodyHtml)
                            ? AzureDevOpsTrackerClient.ConvertHtmlToMarkdown(rc.BodyHtml, ResolveAttachmentUrl, adoOrgUrl)
                            : AzureDevOpsTrackerClient.ReplaceInlineAttachmentUrlsInMarkdown(rc.BodyMarkdown, adoOrgUrl, ResolveAttachmentUrl);

                        if (string.IsNullOrWhiteSpace(renderedBody))
                            renderedBody = "(empty comment)";

                        var fullStoredText = $"{renderedBody}\n\n{marker}";
                        var existingComment = task.Comments.FirstOrDefault(c =>
                            c.Text.Contains(marker, StringComparison.Ordinal));

                        if (existingComment is null)
                        {
                            var added = new TaskComment
                            {
                                TaskItemId = task.Id,
                                Text = fullStoredText,
                                Author = rc.Author,
                                Type = CommentType.Comment,
                                CreatedAt = rc.CreatedAtUtc
                            };
                            task.Comments.Add(added);
                            db.TaskComments.Add(added);
                            commentsSynced++;
                            if (!isNew)
                                updatedTaskIds.Add(task.Id);
                        }
                        else if (!string.Equals(existingComment.Text, fullStoredText, StringComparison.Ordinal)
                            || !string.Equals(existingComment.Author, rc.Author, StringComparison.Ordinal))
                        {
                            existingComment.Text = fullStoredText;
                            existingComment.Author = rc.Author;
                            commentsSynced++;
                            if (!isNew)
                                updatedTaskIds.Add(task.Id);
                        }
                    }
                }

                if (remote.History is { Count: > 0 })
                {
                    foreach (var hist in remote.History)
                    {
                        if (!existingHistoryKeys.Add(hist.EntityKey))
                            continue;

                        var eventType = hist.Revision == 1
                            ? "TaskCreated"
                            : hist.AfterJson is not null && hist.AfterJson.Contains("\"status\":", StringComparison.Ordinal)
                                ? "TaskStatusChanged"
                                : "TaskUpdated";

                        pendingHistoryEvents.Add(new ActivityEvent
                        {
                            ProjectId = project.Id,
                            EntityType = "Task",
                            EntityId = task.Id,
                            EntityKey = hist.EntityKey,
                            TaskId = task.Id,
                            Actor = hist.Actor,
                            EventType = eventType,
                            BeforeJson = hist.BeforeJson,
                            AfterJson = hist.AfterJson,
                            Message = hist.Message,
                            CreatedAt = hist.ChangedAtUtc
                        });
                        historyEventsSynced++;
                    }
                }
            }

            var updated = updatedTaskIds.Count;
            var unchanged = Math.Max(0, syncedPairs.Count(p => !p.IsNew) - updated);

            // Outbound writes are deliberately disabled until explicitly implemented.
            const int pushed = 0;
            var summary = $"Pulled {remoteItems.Count(r => r.MatchesQuery)} from {project.SyncProvider}: " +
                          $"{created} created, {updated} updated, {unchanged} unchanged, " +
                          $"{attachmentsSynced} attachments, {commentsSynced} comments, {historyEventsSynced} history events, " +
                          $"{localOnlyCount} local-only untouched, 0 pushed.";

            if (project.SyncDirection == ProjectSyncDirection.TwoWay)
                summary += " Outbound push is not enabled yet — ran local pull only (no changes pushed).";

            project.LastSyncedAtUtc = now;
            project.LastSyncSummary = summary;
            project.LastSyncError = null;
            project.UpdatedAt = now;

            await db.SaveChangesWithAuditAsync(normalizedActor, ct).ConfigureAwait(false);

            // Persist imported historical ADO timeline events separately from SaveChangesWithAuditAsync so
            // ChangeAudit does not rewrite EntityKey ("ado:{id}:rev:{rev}") or BeforeJson/AfterJson snapshots.
            if (pendingHistoryEvents.Count > 0)
            {
                db.ActivityEvents.AddRange(pendingHistoryEvents);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            logger.LogInformation("Project {ProjectId} sync complete: {Summary}", projectId, summary);

            return new ProjectSyncResult(
                ProjectId: projectId,
                Provider: project.SyncProvider,
                Direction: project.SyncDirection,
                Succeeded: true,
                Created: created,
                Updated: updated,
                Unchanged: unchanged,
                LocalOnlyUntouched: localOnlyCount,
                Pushed: pushed,
                Summary: summary,
                SyncedAtUtc: now,
                AttachmentsSynced: attachmentsSynced,
                CommentsSynced: commentsSynced,
                HistoryEventsSynced: historyEventsSynced);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var errorMessage = ex.Message.Length <= 500 ? ex.Message : ex.Message[..500] + "...";
            logger.LogError(ex, "Project {ProjectId} sync failed ({Provider})", projectId, project.SyncProvider);

            await using var errDb = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            var trackedProject = await errDb.Projects.FirstOrDefaultAsync(p => p.Id == projectId, CancellationToken.None).ConfigureAwait(false);
            if (trackedProject is not null)
            {
                trackedProject.LastSyncError = errorMessage;
                trackedProject.UpdatedAt = now;
                await errDb.SaveChangesWithAuditAsync(normalizedActor, CancellationToken.None).ConfigureAwait(false);
            }

            return new ProjectSyncResult(
                ProjectId: projectId,
                Provider: project.SyncProvider,
                Direction: project.SyncDirection,
                Succeeded: false,
                Created: 0,
                Updated: 0,
                Unchanged: syncedByNumber.Count,
                LocalOnlyUntouched: localOnlyCount,
                Pushed: 0,
                Summary: $"Sync failed: {errorMessage}",
                SyncedAtUtc: now,
                Error: errorMessage);
        }
    }

    public async Task<int> SyncDueProjectsAsync(CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var candidates = await db.Projects
            .AsNoTracking()
            .Where(p => p.SyncEnabled && p.SyncProvider != ProjectSyncProvider.None && p.SyncIntervalHours > 0)
            .Select(p => new { p.Id, p.SyncIntervalHours, p.LastSyncedAtUtc })
            .ToListAsync(ct).ConfigureAwait(false);

        var dueIds = candidates
            .Where(p => p.LastSyncedAtUtc is null || (now - p.LastSyncedAtUtc.Value) >= TimeSpan.FromHours(p.SyncIntervalHours))
            .Select(p => p.Id)
            .ToList();

        var ran = 0;
        foreach (var projectId in dueIds)
        {
            if (ct.IsCancellationRequested)
                break;

            await SyncProjectAsync(projectId, "daily-sync", ct).ConfigureAwait(false);
            ran++;
        }

        return ran;
    }

    // Board-owned readiness fields (Impact, Plan, PlanUpdatedAt, PlanApprovedBy, PlanApprovedAt,
    // StoryPoints, AcceptanceCriteria, Project.ReadinessPolicy) are never overwritten by inbound sync.
    private static bool ApplyRemoteCoreUpdate(
        AppDbContext db,
        Project project,
        TaskItem task,
        ExternalWorkItemLink link,
        RemoteWorkItem remote,
        ref int maxFeatureSortOrder,
        DateTime now)
    {
        var changed = false;
        var nextName = remote.Title.Trim();
        var nextAssignee = string.IsNullOrWhiteSpace(remote.Assignee) ? null : remote.Assignee.Trim();

        if (!string.Equals(task.Name, nextName, StringComparison.Ordinal))
        {
            task.Name = nextName;
            changed = true;
        }

        if (task.Status != remote.MappedStatus)
        {
            task.Status = remote.MappedStatus;
            task.CompletedAt = remote.MappedStatus == WorkStatus.Done ? now : null;
            changed = true;
        }

        if (task.Priority != remote.MappedPriority)
        {
            task.Priority = remote.MappedPriority;
            changed = true;
        }

        if (!string.Equals(task.Assignee, nextAssignee, StringComparison.Ordinal))
        {
            if (!remote.MatchesQuery && !string.IsNullOrWhiteSpace(task.Assignee))
            {
                db.TaskComments.Add(new TaskComment
                {
                    TaskItemId = task.Id,
                    Text = $"Remote assignee updated from '{task.Assignee}' to '{nextAssignee ?? "Unassigned"}' during sync.",
                    Author = "sync",
                    Type = CommentType.AssigneeChange,
                    CreatedAt = now
                });
            }

            task.Assignee = nextAssignee;
            changed = true;
        }

        if (remote.MatchesQuery && !string.IsNullOrWhiteSpace(remote.AreaPath))
        {
            var targetFeature = ResolveOrCreateAreaFeature(db, project, remote.AreaPath, ref maxFeatureSortOrder, now);
            if (!ReferenceEquals(task.Feature, targetFeature) && (targetFeature.Id == 0 || task.FeatureId != targetFeature.Id))
            {
                task.Feature = targetFeature;
                if (targetFeature.Id > 0)
                    task.FeatureId = targetFeature.Id;
                changed = true;
            }
        }

        if (!string.Equals(link.Url, remote.WebUrl, StringComparison.Ordinal)
            || !string.Equals(link.ExternalNodeId, remote.ExternalNodeId, StringComparison.Ordinal))
        {
            link.Url = remote.WebUrl;
            link.ExternalNodeId = remote.ExternalNodeId;
            link.UpdatedAt = now;
            changed = true;
        }

        if (changed)
            task.UpdatedAt = now;

        return changed;
    }

    private static string? ReplaceAttachmentPlaceholders(
        string? text,
        IReadOnlyDictionary<string, TaskAttachment>? attMap)
    {
        if (string.IsNullOrEmpty(text) || attMap is null || attMap.Count == 0)
            return text;

        return PlaceholderAttachmentRegex.Replace(text, match =>
        {
            var guid = match.Groups[1].Value;
            return attMap.TryGetValue(guid, out var localAtt) && localAtt.Id > 0
                ? $"/api/attachments/{localAtt.Id}"
                : match.Value;
        });
    }

    private static string? TryNormalizeAdoOrgUrl(string? organization)
    {
        try
        {
            return AzureDevOpsTrackerClient.NormalizeOrganization(organization).OrgUrl;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Feature ResolveOrCreateAreaFeature(
        AppDbContext db,
        Project project,
        string? rawAreaPath,
        ref int maxFeatureSortOrder,
        DateTime now)
    {
        var segments = ParseAreaSegments(rawAreaPath, project.SyncProject);
        if (segments.Count == 0)
            segments = ["Synced Items"];

        Feature? parent = null;
        foreach (var segment in segments)
        {
            var match = project.Features.FirstOrDefault(f =>
                string.Equals(f.Name, segment, StringComparison.OrdinalIgnoreCase)
                && (parent is null
                    ? f.ParentFeatureId is null && f.ParentFeature is null
                    : ReferenceEquals(f.ParentFeature, parent) || (parent.Id > 0 && f.ParentFeatureId == parent.Id)));

            if (match is null)
            {
                maxFeatureSortOrder++;
                match = new Feature
                {
                    ProjectId = project.Id,
                    Project = project,
                    ParentFeatureId = parent is { Id: > 0 } ? parent.Id : null,
                    ParentFeature = parent,
                    Name = segment,
                    SortOrder = maxFeatureSortOrder,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                project.Features.Add(match);
                db.Features.Add(match);
            }

            parent = match;
        }

        return parent!;
    }

    private static List<string> ParseAreaSegments(string? rawAreaPath, string? syncProject)
    {
        if (string.IsNullOrWhiteSpace(rawAreaPath))
            return [];

        var parts = rawAreaPath
            .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (parts.Count > 1
            && !string.IsNullOrWhiteSpace(syncProject)
            && string.Equals(parts[0], syncProject.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            parts.RemoveAt(0);
        }

        return parts;
    }

    private static ExternalProvider ToExternalProvider(ProjectSyncProvider provider) => provider switch
    {
        ProjectSyncProvider.AzureDevOps => ExternalProvider.AzureDevOps,
        ProjectSyncProvider.GitHub => ExternalProvider.GitHub,
        _ => throw new ValidationException($"Unsupported external sync provider '{provider}'.")
    };
}
