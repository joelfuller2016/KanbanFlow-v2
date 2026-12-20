using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>
/// FK-safe, leaf-first deletion of a project's object graph (features → tasks →
/// subtasks/acceptance-criteria/comments, plus requirement-link cleanup). This lives in the
/// SERVICE layer and is shared by BOTH the REST endpoints (<c>ApiEndpoints</c>) and
/// <see cref="TaskService"/>, so the two surfaces delete identically and the service layer
/// never has to depend on the API layer.
///
/// Ordering rules that matter for SQLite's real FK enforcement:
/// <list type="bullet">
///   <item><description><c>Feature.ChildFeatures</c> and <c>Subtask.ChildSubtasks</c> are
///   <c>OnDelete(Restrict)</c> (self-referential), so a parent cannot be removed before its
///   children — both trees are deleted deepest-leaf-first via a memoized depth ordering.</description></item>
///   <item><description><c>TaskComment</c>, <c>TaskDependency</c>/<c>BlockingDependencies</c> are
///   <c>OnDelete(Cascade)</c> and <c>Requirement.FeatureId</c>/<c>TaskItemId</c> are
///   <c>OnDelete(SetNull)</c>; those are handled explicitly here (comments removed, requirement
///   links nulled) so behavior is deterministic and the caller controls the single SaveChanges.</description></item>
/// </list>
/// </summary>
internal static class ProjectGraphDeleter
{
    /// <summary>
    /// Removes every child of <paramref name="projectId"/>: the full feature/task/subtask graph
    /// (via <see cref="DeleteFeatureTreesAsync"/>) and all requirements scoped to the project.
    /// Project-scoped requirements are <c>RemoveRange</c>'d; requirement links to features/tasks
    /// inside the tree are nulled by <see cref="DeleteFeatureTreesAsync"/>. Does NOT remove the
    /// <see cref="Project"/> row itself or call SaveChanges — the caller does both.
    /// </summary>
    public static async Task DeleteProjectChildrenAsync(AppDbContext db, int projectId, CancellationToken ct = default, string? actor = null)
    {
        var projectFeatureIds = await db.Features
            .Where(f => f.ProjectId == projectId)
            .Select(f => f.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        await DeleteFeatureTreesAsync(db, projectFeatureIds, ct).ConfigureAwait(false);

        var requirements = await db.Requirements
            .Where(r => r.ProjectId == projectId)
            .ToListAsync(ct).ConfigureAwait(false);
        db.Requirements.RemoveRange(requirements);
        db.ProjectRepositories.RemoveRange(await db.ProjectRepositories.Where(r => r.ProjectId == projectId).ToListAsync(ct).ConfigureAwait(false));
        // The project's email account bindings go with it, removed through the tracker so the history records each
        // one, as the database cascade would not (KF-37). The accounts and their stored mail stay.
        db.ProjectMailAccounts.RemoveRange(await db.ProjectMailAccounts.Where(b => b.ProjectId == projectId).ToListAsync(ct).ConfigureAwait(false));
        // So do its email links, the project-level ones and those to its features and tasks (made project links above),
        // and its "not this project" marks (KF-38).
        db.MailLinks.RemoveRange(await db.MailLinks.Where(l => l.ProjectId == projectId).ToListAsync(ct).ConfigureAwait(false));
        // And its ties to people and companies (KF-39).
        db.ProjectTies.RemoveRange(await db.ProjectTies.Where(t => t.ProjectId == projectId).ToListAsync(ct).ConfigureAwait(false));
        // And its Files workspace (KF-41): the files through the tracker, each location with its own history event, as
        // removing one does. The copies on disk or in the cloud stay.
        db.ProjectFiles.RemoveRange(await db.ProjectFiles.Where(f => f.ProjectId == projectId).ToListAsync(ct).ConfigureAwait(false));
        foreach (var location in await db.ProjectFileLocations.Where(l => l.ProjectId == projectId).ToListAsync(ct).ConfigureAwait(false))
        {
            Files.FileLocationAudit.Record(db, location, "ProjectFileLocationDeleted", Files.FileLocationAudit.Snapshot(location), actor,
                $"File location '{location.Name}' removed with its project", removed: true);
            db.ProjectFileLocations.Remove(location);
        }
        await DeleteProjectDocumentsLeafFirstAsync(db, projectId, ct).ConfigureAwait(false);
        foreach (var request in await db.WorkRequests.Where(r => r.ProjectId == projectId).ToListAsync(ct).ConfigureAwait(false))
            request.ProjectId = null;
        foreach (var idea in await db.Ideas.Where(i => i.PromotedProjectId == projectId).ToListAsync(ct).ConfigureAwait(false))
            idea.PromotedProjectId = null;
    }

    /// <summary>Deletes a single feature subtree (root + all descendants and their tasks/children).</summary>
    public static async Task DeleteFeatureTreeAsync(AppDbContext db, int rootFeatureId, CancellationToken ct = default)
    {
        await DeleteFeatureTreesAsync(db, [rootFeatureId], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the union of the feature subtrees rooted at <paramref name="rootFeatureIds"/>,
    /// leaf-first. Tasks under any collected feature have their subtasks (leaf-first), acceptance
    /// criteria, and comments removed; requirement links into the tree are nulled.
    /// </summary>
    public static async Task DeleteFeatureTreesAsync(AppDbContext db, List<int> rootFeatureIds, CancellationToken ct = default)
    {
        if (rootFeatureIds.Count == 0) return;

        var allFeatures = await db.Features.ToListAsync(ct).ConfigureAwait(false);
        var featureIds = new HashSet<int>();

        void CollectFeatureAndChildren(int featureId)
        {
            if (!featureIds.Add(featureId)) return;

            foreach (var child in allFeatures.Where(f => f.ParentFeatureId == featureId))
            {
                CollectFeatureAndChildren(child.Id);
            }
        }

        foreach (var rootFeatureId in rootFeatureIds)
        {
            CollectFeatureAndChildren(rootFeatureId);
        }

        var tasks = await db.Tasks
            .Where(t => featureIds.Contains(t.FeatureId))
            .ToListAsync(ct).ConfigureAwait(false);
        var taskIds = tasks.Select(t => t.Id).ToList();

        await EnsureNoNonTerminalExternalWritesAsync(db, taskIds, ct).ConfigureAwait(false);

        var requirements = await db.Requirements
            .Where(r => (r.FeatureId.HasValue && featureIds.Contains(r.FeatureId.Value)) ||
                        (r.TaskItemId.HasValue && taskIds.Contains(r.TaskItemId.Value)))
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var requirement in requirements)
        {
            if (requirement.FeatureId.HasValue && featureIds.Contains(requirement.FeatureId.Value))
                requirement.FeatureId = null;
            if (requirement.TaskItemId.HasValue && taskIds.Contains(requirement.TaskItemId.Value))
                requirement.TaskItemId = null;
        }

        // Email links to these features become project links, as the foreign key's SET NULL would make them,
        // but tracked, so the change is in the history (KF-38). Task links are handled in DeleteTaskLinksAsync.
        var featureMailLinks = await db.MailLinks.Where(l => l.FeatureId != null && featureIds.Contains(l.FeatureId.Value)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var link in featureMailLinks)
            link.FeatureId = null;
        await RemoveRepeatedMailLinksAsync(db, featureMailLinks, ct).ConfigureAwait(false);

        if (taskIds.Count > 0)
        {
            await DeleteSubtasksForTasksAsync(db, taskIds, ct).ConfigureAwait(false);
            await DeleteAcceptanceCriteriaForTasksAsync(db, taskIds, ct).ConfigureAwait(false);

            await DeleteTaskLinksAsync(db, taskIds, ct).ConfigureAwait(false);

            var taskParentById = tasks.ToDictionary(t => t.Id, t => t.ParentTaskId);
            var taskDepthCache = new Dictionary<int, int>(tasks.Count);
            var orderedTasks = tasks
                .OrderByDescending(t => GetNodeDepth(t.Id, taskParentById, taskDepthCache, new HashSet<int>()))
                .ToList();
            db.Tasks.RemoveRange(orderedTasks);
        }

        foreach (var request in await db.WorkRequests.Where(r => r.FeatureId != null && featureIds.Contains(r.FeatureId.Value)).ToListAsync(ct).ConfigureAwait(false))
            request.FeatureId = null;

        // Features are self-referential Restrict, so remove the deepest first. Depth is memoized
        // (O(N) total) instead of an O(N²) per-node parent scan.
        var parentByFeatureId = allFeatures.ToDictionary(f => f.Id, f => f.ParentFeatureId);
        var featureDepthCache = new Dictionary<int, int>(allFeatures.Count);

        var featuresToRemove = allFeatures
            .Where(f => featureIds.Contains(f.Id))
            .OrderByDescending(f => GetFeatureDepth(f.Id, parentByFeatureId, featureDepthCache, new HashSet<int>()))
            .ToList();
        db.Features.RemoveRange(featuresToRemove);
    }

    /// <summary>Deletes a single subtask subtree (root + descendants), leaf-first, within its owning task.</summary>
    public static async Task DeleteSubtaskTreeAsync(AppDbContext db, int rootSubtaskId, CancellationToken ct = default)
    {
        var root = await db.Subtasks.FindAsync([rootSubtaskId], ct).ConfigureAwait(false);
        if (root is null) return;

        var allSubtasksForTask = await db.Subtasks
            .Where(s => s.TaskItemId == root.TaskItemId)
            .ToListAsync(ct).ConfigureAwait(false);

        var subtaskIds = new HashSet<int>();
        CollectSubtaskAndChildren(rootSubtaskId, allSubtasksForTask, subtaskIds);

        var parentBySubtaskId = allSubtasksForTask.ToDictionary(s => s.Id, s => s.ParentSubtaskId);
        var depthCache = new Dictionary<int, int>(allSubtasksForTask.Count);

        var subtasksToRemove = allSubtasksForTask
            .Where(s => subtaskIds.Contains(s.Id))
            .OrderByDescending(s => GetSubtaskDepth(s.Id, parentBySubtaskId, depthCache, new HashSet<int>()))
            .ToList();

        db.Subtasks.RemoveRange(subtasksToRemove);
    }

    /// <summary>
    /// Removes ALL subtasks belonging to <paramref name="taskIds"/>, leaf-first. Subtask.ChildSubtasks
    /// is <c>OnDelete(Restrict)</c>, so deepest-depth nodes are removed before their parents. This is
    /// the single home for leaf-first subtask removal, used by both the project/feature cascade and the
    /// per-task delete path.
    /// </summary>
    public static async Task DeleteSubtasksForTasksAsync(AppDbContext db, List<int> taskIds, CancellationToken ct = default)
    {
        if (taskIds.Count == 0) return;

        var subtasks = await db.Subtasks
            .Where(s => taskIds.Contains(s.TaskItemId))
            .ToListAsync(ct).ConfigureAwait(false);
        if (subtasks.Count == 0) return;

        // Build id -> parentSubtaskId once (O(n)), then memoize each node's depth so the ordering is
        // O(n) total instead of O(n²) (the old per-node FirstOrDefault scan).
        var parentById = subtasks.ToDictionary(s => s.Id, s => s.ParentSubtaskId);
        var depthCache = new Dictionary<int, int>(subtasks.Count);

        var orderedSubtasks = subtasks
            .OrderByDescending(s => GetSubtaskDepth(s.Id, parentById, depthCache, new HashSet<int>()))
            .ToList();

        db.Subtasks.RemoveRange(orderedSubtasks);
    }

    /// <summary>Convenience overload for removing the subtasks of a single task.</summary>
    public static Task DeleteSubtasksForTaskAsync(AppDbContext db, int taskId, CancellationToken ct = default)
        => DeleteSubtasksForTasksAsync(db, [taskId], ct);

    // Load cascades and SetNull effects explicitly so their prior values enter the durable audit.
    public static async Task DeleteTaskLinksAsync(AppDbContext db, List<int> taskIds, CancellationToken ct = default)
    {
        // Load durable links before the database cascade so their complete deletion
        // snapshots join the same audit transaction as the task graph.
        db.ExternalWorkItemLinks.RemoveRange(await db.ExternalWorkItemLinks
            .Where(link => taskIds.Contains(link.TaskId)).ToListAsync(ct).ConfigureAwait(false));
        db.TaskComments.RemoveRange(await db.TaskComments.Where(c => taskIds.Contains(c.TaskItemId)).ToListAsync(ct).ConfigureAwait(false));
        db.TaskAttachments.RemoveRange(await db.TaskAttachments.Where(a => taskIds.Contains(a.TaskItemId)).ToListAsync(ct).ConfigureAwait(false));
        db.TaskDocumentLinks.RemoveRange(await db.TaskDocumentLinks.Where(l => taskIds.Contains(l.TaskItemId)).ToListAsync(ct).ConfigureAwait(false));
        db.TaskDependencies.RemoveRange(await db.TaskDependencies
            .Where(d => taskIds.Contains(d.TaskItemId) || taskIds.Contains(d.DependsOnTaskItemId)).ToListAsync(ct).ConfigureAwait(false));
        foreach (var requirement in await db.Requirements.Where(r => r.TaskItemId != null && taskIds.Contains(r.TaskItemId.Value)).ToListAsync(ct).ConfigureAwait(false))
            requirement.TaskItemId = null;
        // Email links to these tasks become links to the project, tracked so the history records the change (KF-38).
        var taskMailLinks = await db.MailLinks.Where(l => l.TaskItemId != null && taskIds.Contains(l.TaskItemId.Value)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var link in taskMailLinks)
            link.TaskItemId = null;
        await RemoveRepeatedMailLinksAsync(db, taskMailLinks, ct).ConfigureAwait(false);
        var mappings = await db.PlannedTasks.Include(w => w.Evidence).Where(w => taskIds.Contains(w.TaskItemId)).ToListAsync(ct).ConfigureAwait(false);
        db.TaskEvidence.RemoveRange(mappings.SelectMany(w => w.Evidence));
        db.PlannedTasks.RemoveRange(mappings);
    }

    /// <summary>
    /// Email links of a deleted task or feature that became project links can repeat a project link their email or
    /// conversation already has. One stays per target, as when conversations merge; the removals are tracked, so
    /// the history records them.
    /// </summary>
    private static async Task RemoveRepeatedMailLinksAsync(AppDbContext db, IReadOnlyList<MailLink> changed, CancellationToken ct)
    {
        if (changed.Count == 0) return;
        var projectIds = changed.Select(l => l.ProjectId).Distinct().ToList();
        var messageIds = changed.Select(l => l.MailMessageId).OfType<int>().Distinct().ToList();
        var conversationIds = changed.Select(l => l.MailConversationId).OfType<int>().Distinct().ToList();
        // Tracked instances come back with their unsaved change (the task or feature now null).
        var sameTargets = await db.MailLinks.Where(l => projectIds.Contains(l.ProjectId)
            && ((l.MailMessageId != null && messageIds.Contains(l.MailMessageId.Value))
                || (l.MailConversationId != null && conversationIds.Contains(l.MailConversationId.Value)))).ToListAsync(ct).ConfigureAwait(false);
        var redundant = sameTargets.Where(l => db.Entry(l).State != EntityState.Deleted)
            .GroupBy(l => (l.ProjectId, l.MailMessageId, l.MailConversationId))
            .SelectMany(MailLinkMerge.Redundant)
            .ToList();
        db.MailLinks.RemoveRange(redundant);
    }

    public static async Task DeleteIdeaRequestsAsync(AppDbContext db, int ideaId, CancellationToken ct = default)
    {
        var requests = await db.WorkRequests.AsSplitQuery().Where(r => r.IdeaId == ideaId)
            .Include(r => r.Messages).Include(r => r.Briefs).Include(r => r.Plans).Include(r => r.Results)
            .Include(r => r.WorkItems).ThenInclude(w => w.Evidence).ToListAsync(ct).ConfigureAwait(false);
        // EF now knows every cascading row; DetectChanges exposes those deletions to ChangeAudit.
        db.WorkRequests.RemoveRange(requests);
    }

    /// <summary>
    /// A task cannot disappear while an issue create may still be in flight. The journal has no
    /// task FK so its audit evidence survives deletion, but finalization needs the originating task
    /// to exist. Call this before every task/feature/project graph removal (#336).
    /// </summary>
    public static async Task EnsureNoNonTerminalExternalWritesAsync(
        AppDbContext db,
        IReadOnlyCollection<int> taskIds,
        CancellationToken ct = default)
    {
        if (taskIds.Count == 0) return;

        var operation = await db.ExternalWriteOperations
            .AsNoTracking()
            .Where(operation => taskIds.Contains(operation.TaskId) &&
                operation.State != ExternalWriteState.Completed &&
                operation.State != ExternalWriteState.DefinitiveFailure)
            .OrderBy(operation => operation.Id)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (operation is null) return;

        throw new ExternalWorkItemConflictException(
            "external-operation-blocks-delete",
            $"Task {operation.TaskId} cannot be deleted while external write operation " +
            $"{operation.OperationId:D} is {operation.State}.",
            operation.TaskId,
            operation.Provider,
            operation.OperationId,
            operation.State,
            operation.LeaseExpiresAt);
    }

    /// <summary>Removes all acceptance criteria belonging to <paramref name="taskIds"/>.</summary>
    public static async Task DeleteAcceptanceCriteriaForTasksAsync(AppDbContext db, List<int> taskIds, CancellationToken ct = default)
    {
        if (taskIds.Count == 0) return;

        var criteria = await db.AcceptanceCriteria
            .Where(c => taskIds.Contains(c.TaskItemId))
            .ToListAsync(ct).ConfigureAwait(false);

        db.AcceptanceCriteria.RemoveRange(criteria);
    }

    private static void CollectSubtaskAndChildren(int subtaskId, List<Subtask> allSubtasks, HashSet<int> subtaskIds)
    {
        if (!subtaskIds.Add(subtaskId)) return;

        foreach (var child in allSubtasks.Where(s => s.ParentSubtaskId == subtaskId))
        {
            CollectSubtaskAndChildren(child.Id, allSubtasks, subtaskIds);
        }
    }

    // Memoized depth walk for subtasks: follows parent links via the prebuilt map, caching every
    // node visited along the way. Stops at a root (null parent) or a parent outside this set
    // (defensive). The `visiting` set guards a corrupt self-referential chain from unbounded recursion.
    private static int GetSubtaskDepth(int id, Dictionary<int, int?> parentById, Dictionary<int, int> depthCache, HashSet<int> visiting)
    {
        if (depthCache.TryGetValue(id, out var cached))
            return cached;
        if (!visiting.Add(id))
            return 0; // cycle detected — break defensively

        var parentId = parentById[id];
        int depth;
        if (parentId is null || !parentById.ContainsKey(parentId.Value))
            depth = 0;
        else
            depth = GetSubtaskDepth(parentId.Value, parentById, depthCache, visiting) + 1;

        depthCache[id] = depth;
        return depth;
    }

    // Memoized depth walk for features — same memoized O(N) pattern as the subtask version.
    private static int GetFeatureDepth(int id, Dictionary<int, int?> parentById, Dictionary<int, int> depthCache, HashSet<int> visiting)
    {
        if (depthCache.TryGetValue(id, out var cached))
            return cached;
        if (!visiting.Add(id))
            return 0; // cycle detected — break defensively

        var parentId = parentById[id];
        int depth;
        if (parentId is null || !parentById.ContainsKey(parentId.Value))
            depth = 0;
        else
            depth = GetFeatureDepth(parentId.Value, parentById, depthCache, visiting) + 1;

        depthCache[id] = depth;
        return depth;
    }

    /// <summary>Validates that <paramref name="parentDocumentId"/> belongs to <paramref name="projectId"/> and introduces no cycle.</summary>
    public static async Task<string?> ValidateParentDocumentAsync(
        AppDbContext db,
        int projectId,
        int? docId,
        int? parentDocumentId,
        CancellationToken ct = default)
    {
        if (parentDocumentId is not int targetParentId)
            return null;

        if (docId.HasValue && targetParentId == docId.Value)
            return "A documentation item cannot be its own parent.";

        var projectDocs = await db.ProjectDocuments
            .AsNoTracking()
            .Where(d => d.ProjectId == projectId)
            .Select(d => new { d.Id, d.ParentDocumentId })
            .ToListAsync(ct).ConfigureAwait(false);

        var parentById = projectDocs.ToDictionary(d => d.Id, d => d.ParentDocumentId);
        if (!parentById.ContainsKey(targetParentId))
            return $"Parent documentation item {targetParentId} does not exist in project {projectId}.";

        if (docId is int movingId)
        {
            var visited = new HashSet<int>();
            int? cursor = targetParentId;
            while (cursor is int currId && visited.Add(currId))
            {
                if (currId == movingId)
                    return "Cannot move a folder or page under one of its own descendants.";

                cursor = parentById.TryGetValue(currId, out var up) ? up : null;
            }
        }

        return null;
    }

    /// <summary>Removes all documentation folders/pages in <paramref name="projectId"/> deepest-leaf-first.</summary>
    public static async Task DeleteProjectDocumentsLeafFirstAsync(AppDbContext db, int projectId, CancellationToken ct = default)
    {
        var docs = await db.ProjectDocuments
            .Where(d => d.ProjectId == projectId)
            .ToListAsync(ct).ConfigureAwait(false);
        if (docs.Count == 0)
            return;

        var docIds = docs.Select(d => d.Id).ToList();
        db.TaskDocumentLinks.RemoveRange(await db.TaskDocumentLinks
            .Where(l => docIds.Contains(l.ProjectDocumentId))
            .ToListAsync(ct).ConfigureAwait(false));

        var parentById = docs.ToDictionary(d => d.Id, d => d.ParentDocumentId);
        var depthCache = new Dictionary<int, int>(docs.Count);
        var ordered = docs
            .OrderByDescending(d => GetNodeDepth(d.Id, parentById, depthCache, new HashSet<int>()))
            .ToList();

        db.ProjectDocuments.RemoveRange(ordered);
    }

    /// <summary>Collects <paramref name="rootDocId"/> and all nested sub-folders/sub-pages inside <paramref name="projectId"/> and removes them leaf-first.</summary>
    public static async Task<int> DeleteProjectDocumentSubtreeAsync(AppDbContext db, int projectId, int rootDocId, CancellationToken ct = default)
    {
        var docs = await db.ProjectDocuments
            .Where(d => d.ProjectId == projectId)
            .ToListAsync(ct).ConfigureAwait(false);

        if (docs.All(d => d.Id != rootDocId))
            return 0;

        var subtreeIds = new HashSet<int>();
        void Collect(int id)
        {
            if (!subtreeIds.Add(id)) return;
            foreach (var child in docs.Where(d => d.ParentDocumentId == id))
                Collect(child.Id);
        }
        Collect(rootDocId);

        db.TaskDocumentLinks.RemoveRange(await db.TaskDocumentLinks
            .Where(l => subtreeIds.Contains(l.ProjectDocumentId))
            .ToListAsync(ct).ConfigureAwait(false));

        var parentById = docs.ToDictionary(d => d.Id, d => d.ParentDocumentId);
        var depthCache = new Dictionary<int, int>(docs.Count);
        var ordered = docs
            .Where(d => subtreeIds.Contains(d.Id))
            .OrderByDescending(d => GetNodeDepth(d.Id, parentById, depthCache, new HashSet<int>()))
            .ToList();

        db.ProjectDocuments.RemoveRange(ordered);
        return ordered.Count;
    }

    /// <summary>Validates that <paramref name="parentTaskId"/> belongs to <paramref name="projectId"/> and introduces no cycle.</summary>
    public static async Task<string?> ValidateParentTaskAsync(
        AppDbContext db,
        int projectId,
        int? taskId,
        int? parentTaskId,
        CancellationToken ct = default)
    {
        if (parentTaskId is not int targetParentId)
            return null;

        if (targetParentId <= 0)
            return "Parent task id must be a positive integer.";

        if (taskId.HasValue && targetParentId == taskId.Value)
            return "A task cannot be its own parent.";

        var projectTasks = await db.Tasks
            .AsNoTracking()
            .Where(t => t.Feature.ProjectId == projectId)
            .Select(t => new { t.Id, t.ParentTaskId })
            .ToListAsync(ct).ConfigureAwait(false);

        var parentById = projectTasks.ToDictionary(t => t.Id, t => t.ParentTaskId);
        if (!parentById.ContainsKey(targetParentId))
            return $"Parent task {targetParentId} does not exist in project {projectId}.";

        if (taskId is int movingId)
        {
            var visited = new HashSet<int>();
            int? cursor = targetParentId;
            while (cursor is int currId && visited.Add(currId))
            {
                if (currId == movingId)
                    return "Cannot move a task under one of its own descendants.";

                cursor = parentById.TryGetValue(currId, out var up) ? up : null;
            }
        }

        return null;
    }

    /// <summary>
    /// Collects <paramref name="rootTaskId"/> and all nested descendant <see cref="TaskItem"/>s
    /// within the owning project, ordered deepest-leaf-first so <c>OnDelete(Restrict)</c> on
    /// <see cref="TaskItem.ParentTask"/> is satisfied cleanly.
    /// </summary>
    public static async Task<List<TaskItem>> CollectTaskSubtreeAsync(
        AppDbContext db,
        int rootTaskId,
        CancellationToken ct = default)
    {
        var root = await db.Tasks
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == rootTaskId, ct).ConfigureAwait(false);
        if (root?.Feature is null)
            return [];

        var projectId = root.Feature.ProjectId;
        var projectTasks = await db.Tasks
            .Where(t => t.Feature.ProjectId == projectId)
            .ToListAsync(ct).ConfigureAwait(false);

        var childrenByParent = projectTasks
            .Where(t => t.ParentTaskId.HasValue)
            .GroupBy(t => t.ParentTaskId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var subtreeIds = new HashSet<int>();
        var stack = new Stack<int>();
        stack.Push(rootTaskId);
        while (stack.Count > 0)
        {
            var currentId = stack.Pop();
            if (!subtreeIds.Add(currentId))
                continue;

            if (childrenByParent.TryGetValue(currentId, out var children))
            {
                foreach (var child in children)
                    stack.Push(child.Id);
            }
        }

        var parentById = projectTasks.ToDictionary(t => t.Id, t => t.ParentTaskId);
        var depthCache = new Dictionary<int, int>(projectTasks.Count);

        return projectTasks
            .Where(t => subtreeIds.Contains(t.Id))
            .OrderByDescending(t => GetNodeDepth(t.Id, parentById, depthCache, new HashSet<int>()))
            .ToList();
    }

    private static int GetNodeDepth(int id, Dictionary<int, int?> parentById, Dictionary<int, int> depthCache, HashSet<int> visiting)
    {
        if (depthCache.TryGetValue(id, out var cached))
            return cached;
        if (!visiting.Add(id))
            return 0;

        var parentId = parentById[id];
        int depth = parentId is null || !parentById.ContainsKey(parentId.Value)
            ? 0
            : GetNodeDepth(parentId.Value, parentById, depthCache, visiting) + 1;

        depthCache[id] = depth;
        return depth;
    }
}
