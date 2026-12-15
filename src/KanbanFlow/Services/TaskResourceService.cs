using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services.ExternalSync;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>
/// Manages local file attachments and linked wiki documentation on tasks and nested subtasks.
/// </summary>
public interface ITaskResourceService
{
    Task<TaskAttachment> UploadAttachmentAsync(
        int taskId,
        string fileName,
        string? contentType,
        Stream content,
        string? comment = null,
        string? actor = null,
        bool isInline = false,
        CancellationToken ct = default);

    Task<TaskAttachment?> UpdateAttachmentAsync(
        int attachmentId,
        bool? isInline = null,
        string? comment = null,
        string? actor = null,
        CancellationToken ct = default);

    Task<bool> DeleteAttachmentAsync(
        int attachmentId,
        string? actor = null,
        CancellationToken ct = default);

    Task<TaskDocumentLink> LinkDocumentAsync(
        int taskId,
        int documentId,
        string? actor = null,
        CancellationToken ct = default);

    Task<bool> UnlinkDocumentAsync(
        int taskId,
        int documentId,
        string? actor = null,
        CancellationToken ct = default);

    Task<(ProjectDocument Document, TaskDocumentLink Link)> CreateAndLinkDocumentAsync(
        int taskId,
        string title,
        string? category = null,
        string? content = null,
        string? actor = null,
        CancellationToken ct = default);

    Task<TaskAttachment> AddLinkAsync(
        int taskId,
        string url,
        string? title = null,
        string? comment = null,
        string? actor = null,
        CancellationToken ct = default);
}

public sealed class TaskResourceService(
    IDbContextFactory<AppDbContext> dbFactory,
    TaskAttachmentStorage attachmentStorage) : ITaskResourceService
{
    public const long MaxUploadBytes = 25L * 1024 * 1024;
    public const string LinkContentType = TaskFolderIcons.LinkContentType;
    private const int MaxFileNameLength = 240;
    private const int MaxUrlLength = 2048;

    public static bool IsLinkAttachment(TaskAttachment? attachment) =>
        attachment is not null
        && string.Equals(attachment.ContentType, LinkContentType, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(attachment.SourceUrl);

    public async Task<TaskAttachment> UploadAttachmentAsync(
        int taskId,
        string fileName,
        string? contentType,
        Stream content,
        string? comment = null,
        string? actor = null,
        bool isInline = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (string.IsNullOrWhiteSpace(fileName))
            throw new ValidationException("A non-empty file name is required.");

        var cleanFileName = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(cleanFileName))
            throw new ValidationException("A valid file name is required.");
        if (cleanFileName.Length > MaxFileNameLength)
            cleanFileName = cleanFileName[..MaxFileNameLength];

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var taskInfo = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.Id, ProjectId = t.Feature.ProjectId, t.Name })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (taskInfo is null)
            throw new TaskNotFoundException(taskId);

        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await content.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            if (total > MaxUploadBytes)
                throw new ValidationException($"File exceeds maximum upload size of {MaxUploadBytes / (1024 * 1024)} MB.");

            await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        if (total == 0)
            throw new ValidationException("Cannot upload an empty file.");

        var externalId = $"local:{Guid.NewGuid():N}";
        var resolvedContentType = TaskAttachmentStorage.GuessContentType(cleanFileName, contentType);
        buffer.Position = 0;

        var (relativePath, sizeBytes) = await attachmentStorage
            .SaveAsync(taskId, externalId, cleanFileName, buffer, ct)
            .ConfigureAwait(false);

        var entity = new TaskAttachment
        {
            TaskItemId = taskId,
            ExternalAttachmentId = externalId,
            SourceUrl = string.Empty,
            FileName = cleanFileName,
            ContentType = resolvedContentType,
            SizeBytes = sizeBytes,
            RelativePath = relativePath,
            IsInline = isInline,
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
            CreatedAt = DateTime.UtcNow
        };

        try
        {
            db.TaskAttachments.Add(entity);
            await db.SaveChangesWithAuditAsync(NormalizeActor(actor), ct).ConfigureAwait(false);
            return entity;
        }
        catch
        {
            attachmentStorage.DeleteFileIfExists(relativePath);
            throw;
        }
    }

    public async Task<TaskAttachment?> UpdateAttachmentAsync(
        int attachmentId,
        bool? isInline = null,
        string? comment = null,
        string? actor = null,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var att = await db.TaskAttachments
            .FirstOrDefaultAsync(a => a.Id == attachmentId, ct)
            .ConfigureAwait(false);
        if (att is null)
            return null;

        var changed = false;
        if (isInline.HasValue && att.IsInline != isInline.Value)
        {
            att.IsInline = isInline.Value;
            changed = true;
        }

        if (comment is not null)
        {
            var nextComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
            if (!string.Equals(att.Comment, nextComment, StringComparison.Ordinal))
            {
                att.Comment = nextComment;
                changed = true;
            }
        }

        if (changed)
            await db.SaveChangesWithAuditAsync(NormalizeActor(actor), ct).ConfigureAwait(false);

        return att;
    }

    public async Task<bool> DeleteAttachmentAsync(int attachmentId, string? actor = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var att = await db.TaskAttachments
            .FirstOrDefaultAsync(a => a.Id == attachmentId, ct)
            .ConfigureAwait(false);
        if (att is null)
            return false;

        var relativePath = att.RelativePath;
        db.TaskAttachments.Remove(att);
        await db.SaveChangesWithAuditAsync(NormalizeActor(actor), ct).ConfigureAwait(false);

        attachmentStorage.DeleteFileIfExists(relativePath);
        return true;
    }

    public async Task<TaskDocumentLink> LinkDocumentAsync(
        int taskId,
        int documentId,
        string? actor = null,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var taskProjectId = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => (int?)t.Feature.ProjectId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (taskProjectId is null)
            throw new TaskNotFoundException(taskId);

        var doc = await db.ProjectDocuments
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.ProjectId })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (doc is null)
            throw new ValidationException($"Document {documentId} was not found.");

        if (doc.ProjectId != taskProjectId.Value)
            throw new ValidationException($"Document {documentId} belongs to a different project than task {taskId}.");

        var existing = await db.TaskDocumentLinks
            .FirstOrDefaultAsync(l => l.TaskItemId == taskId && l.ProjectDocumentId == documentId, ct)
            .ConfigureAwait(false);
        if (existing is not null)
            return existing;

        var link = new TaskDocumentLink
        {
            TaskItemId = taskId,
            ProjectDocumentId = documentId,
            CreatedAt = DateTime.UtcNow
        };
        db.TaskDocumentLinks.Add(link);
        await db.SaveChangesWithAuditAsync(NormalizeActor(actor), ct).ConfigureAwait(false);
        return link;
    }

    public async Task<bool> UnlinkDocumentAsync(
        int taskId,
        int documentId,
        string? actor = null,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var link = await db.TaskDocumentLinks
            .FirstOrDefaultAsync(l => l.TaskItemId == taskId && l.ProjectDocumentId == documentId, ct)
            .ConfigureAwait(false);
        if (link is null)
            return false;

        db.TaskDocumentLinks.Remove(link);
        await db.SaveChangesWithAuditAsync(NormalizeActor(actor), ct).ConfigureAwait(false);
        return true;
    }

    public async Task<(ProjectDocument Document, TaskDocumentLink Link)> CreateAndLinkDocumentAsync(
        int taskId,
        string title,
        string? category = null,
        string? content = null,
        string? actor = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ValidationException("Document title is required.");

        var trimmedTitle = title.Trim();
        if (trimmedTitle.Length > 200)
            throw new ValidationException("Document title must be at most 200 characters.");

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        var projectId = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => (int?)t.Feature.ProjectId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (projectId is null)
            throw new TaskNotFoundException(taskId);

        var maxSort = (await db.ProjectDocuments
            .Where(d => d.ProjectId == projectId.Value)
            .Select(d => (int?)d.SortOrder)
            .MaxAsync(ct).ConfigureAwait(false)) ?? 0;

        var normalizedActor = NormalizeActor(actor);
        var now = DateTime.UtcNow;
        var doc = new ProjectDocument
        {
            ProjectId = projectId.Value,
            Title = trimmedTitle,
            Category = string.IsNullOrWhiteSpace(category) ? "Task Reference" : category.Trim(),
            Content = content ?? string.Empty,
            SortOrder = maxSort + 1,
            UpdatedBy = normalizedActor,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ProjectDocuments.Add(doc);
        await db.SaveChangesWithAuditAsync(normalizedActor, ct).ConfigureAwait(false);

        var link = new TaskDocumentLink
        {
            TaskItemId = taskId,
            ProjectDocumentId = doc.Id,
            CreatedAt = now
        };
        db.TaskDocumentLinks.Add(link);
        await db.SaveChangesWithAuditAsync(normalizedActor, ct).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (doc, link);
    }

    public async Task<TaskAttachment> AddLinkAsync(
        int taskId,
        string url,
        string? title = null,
        string? comment = null,
        string? actor = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ValidationException("A link URL is required.");

        var trimmedUrl = url.Trim();
        if (trimmedUrl.Length > MaxUrlLength)
            throw new ValidationException($"Link URL must be at most {MaxUrlLength} characters.");

        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ValidationException("Link URL must be a valid http:// or https:// address.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var exists = await db.Tasks
            .AsNoTracking()
            .AnyAsync(t => t.Id == taskId, ct)
            .ConfigureAwait(false);
        if (!exists)
            throw new TaskNotFoundException(taskId);

        string displayTitle;
        if (!string.IsNullOrWhiteSpace(title))
        {
            displayTitle = title.Trim();
            if (displayTitle.Length > MaxFileNameLength)
                displayTitle = displayTitle[..MaxFileNameLength];
        }
        else
        {
            var path = uri.AbsolutePath;
            var raw = string.IsNullOrEmpty(path) || path == "/"
                ? uri.Host
                : $"{uri.Host}{path.TrimEnd('/')}";
            displayTitle = raw.Length > 120 ? raw[..120] : raw;
        }

        var entity = new TaskAttachment
        {
            TaskItemId = taskId,
            ExternalAttachmentId = $"link:{Guid.NewGuid():N}",
            SourceUrl = uri.AbsoluteUri,
            FileName = displayTitle,
            ContentType = LinkContentType,
            SizeBytes = 0,
            RelativePath = string.Empty,
            IsInline = false,
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
            CreatedAt = DateTime.UtcNow
        };

        db.TaskAttachments.Add(entity);
        await db.SaveChangesWithAuditAsync(NormalizeActor(actor), ct).ConfigureAwait(false);
        return entity;
    }

    private static string NormalizeActor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? "User" : actor.Trim();
}

/// <summary>An ancestor task along with the attachments and documentation attached directly to it.</summary>
public sealed record TaskFolderAncestor(
    TaskItem Task,
    IReadOnlyList<TaskAttachment> Attachments,
    IReadOnlyList<ProjectDocument> Documents);

/// <summary>An attachment inherited by a child task from one of its ancestor tasks.</summary>
public sealed record InheritedTaskAttachment(
    int SourceTaskId,
    string SourceTaskName,
    TaskAttachment Attachment);

/// <summary>A linked documentation page inherited by a child task from an ancestor task.</summary>
public sealed record InheritedTaskDocument(
    int SourceTaskId,
    string SourceTaskName,
    ProjectDocument Document);

/// <summary>Recursive task-as-folder tree node containing own files, linked docs, and child folders.</summary>
public sealed record TaskFolderNode(
    TaskItem Task,
    IReadOnlyList<TaskAttachment> Attachments,
    IReadOnlyList<ProjectDocument> Documents,
    IReadOnlyList<TaskFolderNode> Children,
    int TotalDescendants,
    int CompletedDescendants,
    int TotalAttachmentsInSubtree,
    int TotalDocumentsInSubtree);

/// <summary>Resolved folder-hierarchy snapshot for a task and all of its ancestors/descendants.</summary>
public sealed record TaskFolderSnapshot(
    IReadOnlyList<TaskFolderAncestor> Ancestors,
    IReadOnlyList<InheritedTaskAttachment> InheritedAttachments,
    IReadOnlyList<InheritedTaskDocument> InheritedDocuments,
    TaskFolderNode CurrentFolder);

/// <summary>Phase-rooted folder tree containing all top-level and nested tasks inside a Phase/Feature.</summary>
public sealed record TaskPhaseFolderTree(
    int FeatureId,
    string FeatureName,
    string PhaseColor,
    IReadOnlyList<string> ParentFeaturePath,
    IReadOnlyList<TaskFolderNode> RootTasks,
    int TotalTasks,
    int CompletedTasks,
    int TotalAttachments,
    int TotalDocuments,
    IReadOnlySet<int> ActiveAncestorIds);

/// <summary>
/// Pure, DB-free cycle-safe builder that projects a task's ancestor chain, inherited parent
/// attachments/documentation, and recursive child subtask folder tree.
/// </summary>
public static class TaskFolderHierarchy
{
    public static TaskPhaseFolderTree? BuildPhaseFlow(
        int currentTaskId,
        IReadOnlyCollection<TaskItem>? projectTasks,
        IReadOnlyCollection<Feature>? projectFeatures,
        IReadOnlyCollection<ProjectDocument>? projectDocuments)
    {
        if (projectTasks is null || projectTasks.Count == 0)
            return null;

        var byId = new Dictionary<int, TaskItem>(projectTasks.Count);
        foreach (var t in projectTasks)
        {
            byId.TryAdd(t.Id, t);
        }

        if (!byId.TryGetValue(currentTaskId, out var current))
            return null;

        var featuresById = new Dictionary<int, Feature>();
        if (projectFeatures is not null)
        {
            foreach (var f in projectFeatures)
            {
                featuresById.TryAdd(f.Id, f);
            }
        }

        featuresById.TryGetValue(current.FeatureId, out var currentFeature);
        var featureName = currentFeature?.Name ?? current.Feature?.Name ?? "Phase";
        var phaseColors = TaskVisuals.BuildFeaturePhaseColors(projectFeatures);
        var phaseColor = phaseColors.TryGetValue(current.FeatureId, out var resolvedColor)
            ? resolvedColor
            : TaskVisuals.DefaultPhaseColor;

        var parentFeaturePath = new List<string>();
        var visitedFeatures = new HashSet<int> { current.FeatureId };
        var parentFeatureCursor = currentFeature?.ParentFeatureId;
        while (parentFeatureCursor is int fid
               && visitedFeatures.Add(fid)
               && featuresById.TryGetValue(fid, out var parentFeature))
        {
            parentFeaturePath.Add(parentFeature.Name);
            parentFeatureCursor = parentFeature.ParentFeatureId;
        }
        parentFeaturePath.Reverse();

        var docsById = new Dictionary<int, ProjectDocument>();
        if (projectDocuments is not null)
        {
            foreach (var d in projectDocuments)
                docsById.TryAdd(d.Id, d);
        }

        var phaseById = new Dictionary<int, TaskItem>();
        foreach (var t in byId.Values)
        {
            if (t.FeatureId == current.FeatureId)
                phaseById[t.Id] = t;
        }

        var childrenByParent = new Dictionary<int, List<TaskItem>>();
        var topLevelTasks = new List<TaskItem>();
        foreach (var t in phaseById.Values)
        {
            if (t.ParentTaskId is int pid && pid != t.Id && phaseById.ContainsKey(pid))
            {
                if (!childrenByParent.TryGetValue(pid, out var list))
                {
                    list = [];
                    childrenByParent[pid] = list;
                }
                list.Add(t);
            }
            else
            {
                topLevelTasks.Add(t);
            }
        }

        topLevelTasks.Sort((a, b) => TaskOrdering.Compare(a.SortOrder, a.Id, b));
        foreach (var list in childrenByParent.Values)
        {
            list.Sort((a, b) => TaskOrdering.Compare(a.SortOrder, a.Id, b));
        }

        var activeAncestorIds = new HashSet<int>();
        var visitedAncestors = new HashSet<int> { current.Id };
        var cursor = current.ParentTaskId;
        while (cursor is int pid && visitedAncestors.Add(pid) && phaseById.TryGetValue(pid, out var parentTask))
        {
            activeAncestorIds.Add(pid);
            cursor = parentTask.ParentTaskId;
        }

        var subtreeVisited = new HashSet<int>();
        var rootNodes = new List<TaskFolderNode>(topLevelTasks.Count);
        var totalTasks = 0;
        var completedTasks = 0;
        var totalAttachments = 0;
        var totalDocuments = 0;

        void AppendRoot(TaskItem rootTask)
        {
            var node = BuildNode(rootTask, docsById, childrenByParent, subtreeVisited);
            rootNodes.Add(node);
            totalTasks += 1 + node.TotalDescendants;
            completedTasks += (rootTask.Status == WorkStatus.Done ? 1 : 0) + node.CompletedDescendants;
            totalAttachments += node.TotalAttachmentsInSubtree;
            totalDocuments += node.TotalDocumentsInSubtree;
        }

        foreach (var rootTask in topLevelTasks)
        {
            AppendRoot(rootTask);
        }

        // Guard against disconnected cycles inside corrupted data so every phase task still renders.
        if (subtreeVisited.Count < phaseById.Count)
        {
            var remaining = phaseById.Values
                .Where(t => !subtreeVisited.Contains(t.Id))
                .ToList();
            remaining.Sort((a, b) => TaskOrdering.Compare(a.SortOrder, a.Id, b));
            foreach (var orphan in remaining)
            {
                if (!subtreeVisited.Contains(orphan.Id))
                    AppendRoot(orphan);
            }
        }

        return new TaskPhaseFolderTree(
            current.FeatureId,
            featureName,
            phaseColor,
            parentFeaturePath,
            rootNodes,
            totalTasks,
            completedTasks,
            totalAttachments,
            totalDocuments,
            activeAncestorIds);
    }

    public static TaskFolderSnapshot? Build(
        int currentTaskId,
        IReadOnlyCollection<TaskItem>? projectTasks,
        IReadOnlyCollection<ProjectDocument>? projectDocuments)
    {
        if (projectTasks is null || projectTasks.Count == 0)
            return null;

        var byId = new Dictionary<int, TaskItem>(projectTasks.Count);
        foreach (var t in projectTasks)
        {
            byId.TryAdd(t.Id, t);
        }

        if (!byId.TryGetValue(currentTaskId, out var current))
            return null;

        var docsById = new Dictionary<int, ProjectDocument>();
        if (projectDocuments is not null)
        {
            foreach (var d in projectDocuments)
                docsById.TryAdd(d.Id, d);
        }

        var childrenByParent = new Dictionary<int, List<TaskItem>>();
        foreach (var t in projectTasks)
        {
            if (t.ParentTaskId is int pid && pid != t.Id && byId.ContainsKey(pid))
            {
                if (!childrenByParent.TryGetValue(pid, out var list))
                {
                    list = [];
                    childrenByParent[pid] = list;
                }
                list.Add(t);
            }
        }

        foreach (var list in childrenByParent.Values)
        {
            list.Sort((a, b) => TaskOrdering.Compare(a.SortOrder, a.Id, b));
        }

        // Build ancestor chain root -> immediate parent, guarded against cycles.
        var ancestorTasksReversed = new List<TaskItem>();
        var visitedAncestors = new HashSet<int> { current.Id };
        var cursor = current.ParentTaskId;
        while (cursor is int pid && visitedAncestors.Add(pid) && byId.TryGetValue(pid, out var parent))
        {
            ancestorTasksReversed.Add(parent);
            cursor = parent.ParentTaskId;
        }
        ancestorTasksReversed.Reverse();

        var ancestors = new List<TaskFolderAncestor>(ancestorTasksReversed.Count);
        var inheritedAttachments = new List<InheritedTaskAttachment>();
        var inheritedDocuments = new List<InheritedTaskDocument>();
        var seenDocIds = new HashSet<int>();

        foreach (var anc in ancestorTasksReversed)
        {
            var ancAttachments = OrderedAttachments(anc);
            var ancDocs = OrderedDocuments(anc, docsById);
            ancestors.Add(new TaskFolderAncestor(anc, ancAttachments, ancDocs));

            foreach (var att in ancAttachments)
            {
                inheritedAttachments.Add(new InheritedTaskAttachment(anc.Id, anc.Name, att));
            }

            foreach (var doc in ancDocs)
            {
                if (seenDocIds.Add(doc.Id))
                {
                    inheritedDocuments.Add(new InheritedTaskDocument(anc.Id, anc.Name, doc));
                }
            }
        }

        var subtreeVisited = new HashSet<int>();
        var currentFolder = BuildNode(current, docsById, childrenByParent, subtreeVisited);

        return new TaskFolderSnapshot(ancestors, inheritedAttachments, inheritedDocuments, currentFolder);
    }

    private static TaskFolderNode BuildNode(
        TaskItem task,
        IReadOnlyDictionary<int, ProjectDocument> docsById,
        IReadOnlyDictionary<int, List<TaskItem>> childrenByParent,
        HashSet<int> visited)
    {
        if (!visited.Add(task.Id))
        {
            return new TaskFolderNode(
                task,
                OrderedAttachments(task),
                OrderedDocuments(task, docsById),
                [],
                0,
                0,
                0,
                0);
        }

        var ownAttachments = OrderedAttachments(task);
        var ownDocuments = OrderedDocuments(task, docsById);
        var childNodes = new List<TaskFolderNode>();

        var descendantsTotal = 0;
        var descendantsCompleted = 0;
        var subtreeAtt = ownAttachments.Count;
        var subtreeDocs = ownDocuments.Count;

        if (childrenByParent.TryGetValue(task.Id, out var kids))
        {
            foreach (var kid in kids)
            {
                if (visited.Contains(kid.Id))
                    continue;

                var kidNode = BuildNode(kid, docsById, childrenByParent, visited);
                childNodes.Add(kidNode);
                descendantsTotal += 1 + kidNode.TotalDescendants;
                descendantsCompleted += (kid.Status == WorkStatus.Done ? 1 : 0) + kidNode.CompletedDescendants;
                subtreeAtt += kidNode.TotalAttachmentsInSubtree;
                subtreeDocs += kidNode.TotalDocumentsInSubtree;
            }
        }

        return new TaskFolderNode(
            task,
            ownAttachments,
            ownDocuments,
            childNodes,
            descendantsTotal,
            descendantsCompleted,
            subtreeAtt,
            subtreeDocs);
    }

    private static IReadOnlyList<TaskAttachment> OrderedAttachments(TaskItem task) =>
        task.Attachments is null || task.Attachments.Count == 0
            ? []
            : task.Attachments.OrderBy(a => a.IsInline).ThenBy(a => a.Id).ToList();

    private static IReadOnlyList<ProjectDocument> OrderedDocuments(
        TaskItem task,
        IReadOnlyDictionary<int, ProjectDocument> docsById)
    {
        if (task.DocumentLinks is null || task.DocumentLinks.Count == 0)
            return [];

        var list = new List<ProjectDocument>(task.DocumentLinks.Count);
        var seen = new HashSet<int>();
        foreach (var link in task.DocumentLinks)
        {
            var doc = link.ProjectDocument ?? (docsById.TryGetValue(link.ProjectDocumentId, out var resolved) ? resolved : null);
            if (doc is not null && seen.Add(doc.Id))
                list.Add(doc);
        }

        return list.OrderByDescending(d => d.IsPinned).ThenBy(d => d.SortOrder).ThenBy(d => d.Title).ToList();
    }
}
