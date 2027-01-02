using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

/// <summary>
/// Cross-project and per-project read queries over tasks, assignments, active worker claims,
/// and Fleet-ready workload snapshots.
/// </summary>
public interface ITaskQueryService
{
    /// <summary>
    /// Queries tasks across all projects or scoped project(s)/feature(s) with assignment, active-claim,
    /// status, priority, blocker, external link, and text search filters plus rollup counts.
    /// </summary>
    Task<TaskQueryResult> QueryTasksAsync(TaskQueryFilter filter, CancellationToken ct = default);

    /// <summary>
    /// Summarizes who (person or AI session) is actively working on or assigned to tasks across
    /// all projects or within a single project, plus unclaimed InProgress work and stale claims.
    /// </summary>
    Task<ActiveWorkSnapshot> GetActiveWorkAsync(ActiveWorkFilter filter, CancellationToken ct = default);
}

/// <summary>Filter, sort, and pagination parameters for <see cref="ITaskQueryService.QueryTasksAsync"/>.</summary>
public sealed record TaskQueryFilter(
    int? ProjectId = null,
    IReadOnlyList<int>? ProjectIds = null,
    int? FeatureId = null,
    bool IncludeSubfeatures = true,
    int? ParentTaskId = null,
    bool IncludeSubtasks = true,
    string? Assignee = null,
    string? ClaimedBy = null,
    string? Worker = null,
    bool ExactMatch = false,
    bool? UnassignedOnly = null,
    bool? ClaimedOnly = null,
    bool? ActiveWorkOnly = null,
    bool IncludeStaleClaims = false,
    IReadOnlyList<WorkStatus>? Statuses = null,
    bool ExcludeDone = false,
    IReadOnlyList<TaskPriority>? Priorities = null,
    bool? IsBlocked = null,
    bool? HasExternalLink = null,
    string? ExternalProvider = null,
    int? ExternalNumber = null,
    string? ExternalRepo = null,
    string? Query = null,
    DateTime? UpdatedSinceUtc = null,
    DateTime? UpdatedBeforeUtc = null,
    bool IncludeDescription = false,
    string? SortBy = null,
    string? SortDir = null,
    int Limit = 100,
    int Offset = 0,
    bool? Ready = null,
    bool? Estimated = null,
    bool? PlanApproved = null);

/// <summary>Parameters for <see cref="ITaskQueryService.GetActiveWorkAsync"/>.</summary>
public sealed record ActiveWorkFilter(
    int? ProjectId = null,
    string? Worker = null,
    bool ExactMatch = false,
    bool IncludeDone = false);

/// <summary>External work-item reference attached to a queried task (GitHub / Azure DevOps).</summary>
public sealed record TaskQueryExternalLink(
    string Provider,
    string State,
    string RepositoryOwner,
    string RepositoryName,
    int? ExternalNumber,
    string? Url);

/// <summary>Authoritative projected row returned by task query and active-work endpoints.</summary>
public sealed record TaskQueryItem(
    int Id,
    int ProjectId,
    string ProjectName,
    int FeatureId,
    string FeatureName,
    int? ParentTaskId,
    string Name,
    string? ExecutiveSummary,
    string? Description,
    string Status,
    string Priority,
    string? Assignee,
    string? ClaimedBy,
    DateTime? ClaimedAt,
    bool IsClaimActive,
    bool IsClaimStale,
    string? ActiveWorker,
    bool IsBlocked,
    int OpenBlockerCount,
    IReadOnlyList<int> DependsOnTaskIds,
    int? StoryPoints,
    double SortOrder,
    double? CompletionOrder,
    int SubtaskCount,
    int SubtaskDoneCount,
    int AcceptanceCriteriaCount,
    int AcceptanceCriteriaDoneCount,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? CompletedAt,
    IReadOnlyList<TaskQueryExternalLink> ExternalLinks,
    string BoardPath,
    TaskReadinessResult? Readiness = null,
    string? CardType = null);

/// <summary>Aggregated status, priority, and worker counts over the full matched result set.</summary>
public sealed record TaskQuerySummary(
    IReadOnlyDictionary<string, int> ByStatus,
    IReadOnlyDictionary<string, int> ByPriority,
    IReadOnlyDictionary<string, int> ByAssignee,
    IReadOnlyDictionary<string, int> ByClaimedBy,
    int TotalActiveClaims,
    int TotalStaleClaims,
    int TotalUnassigned,
    int TotalBlocked,
    int UnreadyCount = 0,
    int UnestimatedCount = 0);

/// <summary>Paginated result + summary metadata returned by <see cref="ITaskQueryService.QueryTasksAsync"/>.</summary>
public sealed record TaskQueryResult(
    DateTime GeneratedAtUtc,
    int Total,
    int Returned,
    int Limit,
    int Offset,
    bool HasMore,
    TaskQuerySummary Summary,
    IReadOnlyList<TaskQueryItem> Items);

/// <summary>Per-worker active claim and assigned backlog snapshot for Fleet and AI coordination.</summary>
public sealed record WorkerWorkload(
    string Worker,
    int ActiveClaimCount,
    int StaleClaimCount,
    int InProgressCount,
    int AssignedOpenCount,
    int AssignedTotalCount,
    IReadOnlyDictionary<string, int> ByStatus,
    IReadOnlyList<TaskQueryItem> ActiveTasks,
    IReadOnlyList<TaskQueryItem> AssignedTasks);

/// <summary>Top-level totals across all evaluated tasks in an active-work snapshot.</summary>
public sealed record ActiveWorkTotals(
    int WorkerCount,
    int ActiveClaimCount,
    int StaleClaimCount,
    int InProgressCount,
    int UnclaimedInProgressCount,
    int AssignedOpenCount,
    int TotalTasksEvaluated,
    IReadOnlyDictionary<string, int> ByStatus);

/// <summary>Live workload summary showing who is actively working on or assigned to which tasks.</summary>
public sealed record ActiveWorkSnapshot(
    DateTime GeneratedAtUtc,
    double ClaimTtlHours,
    int? ProjectId,
    ActiveWorkTotals Totals,
    IReadOnlyList<WorkerWorkload> Workers,
    IReadOnlyList<TaskQueryItem> UnclaimedInProgress,
    IReadOnlyList<TaskQueryItem> StaleClaims);

/// <inheritdoc />
public sealed class TaskQueryService(
    IDbContextFactory<AppDbContext> dbFactory,
    ClaimTtlSetting? claimTtlSetting = null,
    Func<DateTime>? clock = null) : ITaskQueryService
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;

    private static readonly string[] ValidSortFields =
        ["updatedAt", "createdAt", "priority", "status", "completionOrder", "sortOrder", "name", "id", "claimedAt"];

    private readonly TimeSpan _claimTtl = claimTtlSetting?.Value ?? ClaimPolicy.DefaultTtl;
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    public async Task<TaskQueryResult> QueryTasksAsync(TaskQueryFilter filter, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        if (filter.Offset < 0)
            throw new ValidationException("Offset must be 0 or greater.");

        var normalizedSortBy = NormalizeSortBy(filter.SortBy);
        var descending = NormalizeSortDescending(normalizedSortBy, filter.SortDir);
        var limit = Math.Clamp(filter.Limit, 1, MaxLimit);

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var scopedProjectIds = ResolveProjectScope(filter.ProjectId, filter.ProjectIds);
        HashSet<int>? allowedFeatureIds = null;
        if (filter.FeatureId is int requestedFeatureId)
        {
            if (filter.IncludeSubfeatures)
            {
                var featuresQuery = db.Features.AsNoTracking();
                if (scopedProjectIds is { Count: > 0 })
                    featuresQuery = featuresQuery.Where(f => scopedProjectIds.Contains(f.ProjectId));
                var allFeatures = await featuresQuery.ToListAsync(ct);
                allowedFeatureIds = allFeatures.Any(f => f.Id == requestedFeatureId)
                    ? TaskFilter.ResolveFeatureSubtree(allFeatures, requestedFeatureId)
                    : [];
            }
            else
            {
                allowedFeatureIds = [requestedFeatureId];
            }
        }

        IQueryable<TaskItem> query = db.Tasks.AsNoTracking()
            .Include(t => t.Feature)
                .ThenInclude(f => f.Project)
            .Include(t => t.Subtasks)
            .Include(t => t.AcceptanceCriteria)
            .Include(t => t.Comments)
            .Include(t => t.Dependencies)
                .ThenInclude(d => d.DependsOnTaskItem)
            .Include(t => t.ExternalLinks)
            .AsSplitQuery();

        if (scopedProjectIds is { Count: > 0 })
            query = query.Where(t => scopedProjectIds.Contains(t.Feature.ProjectId));

        if (allowedFeatureIds is not null)
        {
            if (allowedFeatureIds.Count == 0)
            {
                var nowEmpty = _clock();
                return EmptyQueryResult(nowEmpty, limit, filter.Offset);
            }
            query = query.Where(t => allowedFeatureIds.Contains(t.FeatureId));
        }

        if (filter.ParentTaskId is int parentId)
            query = query.Where(t => t.ParentTaskId == parentId);
        else if (!filter.IncludeSubtasks)
            query = query.Where(t => t.ParentTaskId == null);

        if (filter.ExcludeDone)
            query = query.Where(t => t.Status != WorkStatus.Done);

        if (filter.Statuses is { Count: > 0 } statuses)
            query = query.Where(t => statuses.Contains(t.Status));

        if (filter.Priorities is { Count: > 0 } priorities)
            query = query.Where(t => priorities.Contains(t.Priority));

        if (filter.UpdatedSinceUtc is DateTime since)
        {
            var sinceUtc = NormalizeUtc(since);
            query = query.Where(t => t.UpdatedAt >= sinceUtc);
        }

        if (filter.UpdatedBeforeUtc is DateTime before)
        {
            var beforeUtc = NormalizeUtc(before);
            query = query.Where(t => t.UpdatedAt <= beforeUtc);
        }

        var rawTasks = await query.ToListAsync(ct);
        var now = _clock();
        var graphByProject = await LoadReadinessGraphsAsync(
            db,
            rawTasks.Select(t => t.Feature?.ProjectId ?? 0),
            ct);

        var projected = rawTasks
            .Select(t =>
            {
                var projectId = t.Feature?.ProjectId ?? 0;
                var policy = t.Feature?.Project?.ReadinessPolicy ?? ReadinessPolicy.Off;
                var readiness = TaskReadinessEvaluator.EvaluateInGraph(
                    t,
                    policy,
                    graphByProject.GetValueOrDefault(projectId));
                return (Task: t, Item: ProjectTask(t, now, _claimTtl, filter.IncludeDescription, readiness));
            })
            .Where(pair => MatchesPostFilters(pair.Item, filter, pair.Task.Description))
            .Select(pair => pair.Item)
            .ToList();

        var summary = BuildSummary(projected);
        var ordered = SortItems(projected, normalizedSortBy, descending);
        var total = ordered.Count;
        var pageItems = ordered.Skip(filter.Offset).Take(limit).ToList();

        return new TaskQueryResult(
            GeneratedAtUtc: now,
            Total: total,
            Returned: pageItems.Count,
            Limit: limit,
            Offset: filter.Offset,
            HasMore: filter.Offset + pageItems.Count < total,
            Summary: summary,
            Items: pageItems);
    }

    public async Task<ActiveWorkSnapshot> GetActiveWorkAsync(ActiveWorkFilter filter, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        IQueryable<TaskItem> query = db.Tasks.AsNoTracking()
            .Include(t => t.Feature)
                .ThenInclude(f => f.Project)
            .Include(t => t.Subtasks)
            .Include(t => t.AcceptanceCriteria)
            .Include(t => t.Comments)
            .Include(t => t.Dependencies)
                .ThenInclude(d => d.DependsOnTaskItem)
            .Include(t => t.ExternalLinks)
            .AsSplitQuery();

        if (filter.ProjectId is int projectId)
            query = query.Where(t => t.Feature.ProjectId == projectId);

        if (!filter.IncludeDone)
            query = query.Where(t => t.Status != WorkStatus.Done);

        var rawTasks = await query.ToListAsync(ct);
        var now = _clock();
        var graphByProject = await LoadReadinessGraphsAsync(
            db,
            rawTasks.Select(t => t.Feature?.ProjectId ?? 0),
            ct);

        var items = rawTasks
            .Select(t =>
            {
                var pid = t.Feature?.ProjectId ?? 0;
                var policy = t.Feature?.Project?.ReadinessPolicy ?? ReadinessPolicy.Off;
                var readiness = TaskReadinessEvaluator.EvaluateInGraph(
                    t,
                    policy,
                    graphByProject.GetValueOrDefault(pid));
                return ProjectTask(t, now, _claimTtl, includeDescription: false, readiness);
            })
            .OrderByDescending(i => i.IsClaimActive)
            .ThenBy(i => StatusRank(i.Status))
            .ThenByDescending(i => PriorityRank(i.Priority))
            .ThenBy(i => i.CompletionOrder ?? double.MaxValue)
            .ThenBy(i => i.SortOrder)
            .ThenBy(i => i.Id)
            .ToList();

        // Discover canonical worker labels across Assignee + ClaimedBy (case-insensitive merge).
        var canonicalWorkers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            RegisterWorker(canonicalWorkers, item.Assignee);
            RegisterWorker(canonicalWorkers, item.ClaimedBy);
        }

        var workerNames = canonicalWorkers.Values
            .Where(name => MatchesText(name, filter.Worker, filter.ExactMatch))
            .ToList();

        var workers = new List<WorkerWorkload>(workerNames.Count);
        foreach (var worker in workerNames)
        {
            var assigned = items
                .Where(i => ClaimPolicy.IsSameActor(i.Assignee, worker))
                .ToList();
            var activelyClaimed = items
                .Where(i => i.IsClaimActive && ClaimPolicy.IsSameActor(i.ClaimedBy, worker))
                .ToList();
            var staleClaimsForWorker = items
                .Where(i => i.IsClaimStale && ClaimPolicy.IsSameActor(i.ClaimedBy, worker))
                .ToList();

            var activeTasks = activelyClaimed
                .Concat(assigned.Where(i => i.Status == nameof(WorkStatus.InProgress) && !activelyClaimed.Any(c => c.Id == i.Id)))
                .DistinctBy(i => i.Id)
                .OrderByDescending(i => i.IsClaimActive)
                .ThenByDescending(i => PriorityRank(i.Priority))
                .ThenBy(i => i.CompletionOrder ?? double.MaxValue)
                .ThenBy(i => i.SortOrder)
                .ThenBy(i => i.Id)
                .ToList();

            var ownedOrActive = assigned
                .Concat(activelyClaimed)
                .DistinctBy(i => i.Id)
                .ToList();

            var inProgressCount = ownedOrActive.Count(i => i.Status == nameof(WorkStatus.InProgress));
            var assignedOpenCount = assigned.Count(i => i.Status != nameof(WorkStatus.Done));

            workers.Add(new WorkerWorkload(
                Worker: worker,
                ActiveClaimCount: activelyClaimed.Count,
                StaleClaimCount: staleClaimsForWorker.Count,
                InProgressCount: inProgressCount,
                AssignedOpenCount: assignedOpenCount,
                AssignedTotalCount: assigned.Count,
                ByStatus: CountStatuses(ownedOrActive),
                ActiveTasks: activeTasks,
                AssignedTasks: assigned));
        }

        workers = workers
            .OrderByDescending(w => w.ActiveClaimCount)
            .ThenByDescending(w => w.InProgressCount)
            .ThenByDescending(w => w.AssignedOpenCount)
            .ThenBy(w => w.Worker, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var unclaimedInProgress = items
            .Where(i => i.Status == nameof(WorkStatus.InProgress)
                        && !i.IsClaimActive
                        && MatchesWorkerFilter(i, filter.Worker, filter.ExactMatch, includeStaleClaims: true))
            .ToList();

        var staleClaims = items
            .Where(i => i.IsClaimStale
                        && (string.IsNullOrWhiteSpace(filter.Worker) || MatchesText(i.ClaimedBy, filter.Worker, filter.ExactMatch)))
            .ToList();

        var evaluatedForTotals = string.IsNullOrWhiteSpace(filter.Worker)
            ? items
            : items.Where(i => MatchesWorkerFilter(i, filter.Worker, filter.ExactMatch, includeStaleClaims: false)).ToList();

        var totals = new ActiveWorkTotals(
            WorkerCount: workers.Count,
            ActiveClaimCount: evaluatedForTotals.Count(i => i.IsClaimActive),
            StaleClaimCount: evaluatedForTotals.Count(i => i.IsClaimStale),
            InProgressCount: evaluatedForTotals.Count(i => i.Status == nameof(WorkStatus.InProgress)),
            UnclaimedInProgressCount: unclaimedInProgress.Count,
            AssignedOpenCount: evaluatedForTotals.Count(i => !string.IsNullOrWhiteSpace(i.Assignee) && i.Status != nameof(WorkStatus.Done)),
            TotalTasksEvaluated: evaluatedForTotals.Count,
            ByStatus: CountStatuses(evaluatedForTotals));

        return new ActiveWorkSnapshot(
            GeneratedAtUtc: now,
            ClaimTtlHours: Math.Round(_claimTtl.TotalHours, 2),
            ProjectId: filter.ProjectId,
            Totals: totals,
            Workers: workers,
            UnclaimedInProgress: unclaimedInProgress,
            StaleClaims: staleClaims);
    }

    internal static TaskQueryItem ProjectTask(
        TaskItem task,
        DateTime now,
        TimeSpan claimTtl,
        bool includeDescription,
        TaskReadinessResult? readiness = null)
    {
        var hasClaimer = !string.IsNullOrWhiteSpace(task.ClaimedBy);
        var isClaimStale = hasClaimer && ClaimPolicy.IsStale(task.ClaimedBy, task.ClaimedAt, now, claimTtl);
        var isClaimActive = hasClaimer && !isClaimStale;
        var activeWorker = ClaimPolicy.ResolveActiveWorker(task.Status, task.Assignee, task.ClaimedBy, task.ClaimedAt, now, claimTtl);

        var openBlockers = task.Dependencies
            .Where(d => d.DependsOnTaskItem is not null && d.DependsOnTaskItem.Status != WorkStatus.Done)
            .ToList();
        var dependsOnIds = task.Dependencies
            .Select(d => d.DependsOnTaskItemId)
            .Distinct()
            .OrderBy(id => id)
            .ToList();

        var externalLinks = task.ExternalLinks
            .Where(l => l.Kind == ExternalLinkKind.Issue)
            .OrderBy(l => l.Id)
            .Select(l => new TaskQueryExternalLink(
                Provider: l.Provider.ToString(),
                State: l.State.ToString(),
                RepositoryOwner: l.RepositoryOwner,
                RepositoryName: l.RepositoryName,
                ExternalNumber: l.ExternalNumber,
                Url: l.Url))
            .ToList();

        var projectId = task.Feature?.ProjectId ?? 0;
        var projectName = task.Feature?.Project?.Name ?? string.Empty;
        var featureName = task.Feature?.Name ?? string.Empty;

        return new TaskQueryItem(
            Id: task.Id,
            ProjectId: projectId,
            ProjectName: projectName,
            FeatureId: task.FeatureId,
            FeatureName: featureName,
            ParentTaskId: task.ParentTaskId,
            Name: task.Name,
            ExecutiveSummary: task.ExecutiveSummary,
            Description: includeDescription ? task.Description : null,
            Status: task.Status.ToString(),
            Priority: task.Priority.ToString(),
            Assignee: string.IsNullOrWhiteSpace(task.Assignee) ? null : task.Assignee.Trim(),
            ClaimedBy: hasClaimer ? task.ClaimedBy!.Trim() : null,
            ClaimedAt: task.ClaimedAt,
            IsClaimActive: isClaimActive,
            IsClaimStale: isClaimStale,
            ActiveWorker: activeWorker,
            IsBlocked: task.WorkerBlocked || openBlockers.Count > 0,
            OpenBlockerCount: openBlockers.Count,
            DependsOnTaskIds: dependsOnIds,
            StoryPoints: task.StoryPoints,
            SortOrder: task.SortOrder,
            CompletionOrder: task.CompletionOrder,
            SubtaskCount: task.Subtasks.Count,
            SubtaskDoneCount: task.Subtasks.Count(s => s.Completed),
            AcceptanceCriteriaCount: task.AcceptanceCriteria.Count,
            AcceptanceCriteriaDoneCount: task.AcceptanceCriteria.Count(c => c.Completed),
            CreatedAt: task.CreatedAt,
            UpdatedAt: task.UpdatedAt,
            CompletedAt: task.CompletedAt,
            ExternalLinks: externalLinks,
            BoardPath: $"/project/{projectId}?task={task.Id}",
            Readiness: readiness ?? TaskReadinessEvaluator.Evaluate(
                task,
                task.Feature?.Project?.ReadinessPolicy ?? ReadinessPolicy.Off),
            CardType: task.CardType);
    }

    // One readiness graph per project, built once and shared by every task the query evaluates.
    private static async Task<Dictionary<int, TaskReadinessEvaluator.ProjectGraph?>> LoadReadinessGraphsAsync(
        AppDbContext db,
        IEnumerable<int> projectIds,
        CancellationToken ct) =>
        (await LoadHierarchyByProjectAsync(db, projectIds, ct))
            .ToDictionary(p => p.Key, p => TaskReadinessEvaluator.IndexProject(p.Value));

    private static async Task<Dictionary<int, List<TaskItem>>> LoadHierarchyByProjectAsync(
        AppDbContext db,
        IEnumerable<int> projectIds,
        CancellationToken ct)
    {
        var ids = projectIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0)
            return [];

        var rows = await db.Tasks
            .AsNoTracking()
            .Where(t => ids.Contains(t.Feature.ProjectId))
            .Select(t => new
            {
                t.Id,
                t.FeatureId,
                ProjectId = t.Feature.ProjectId,
                t.ParentTaskId,
                t.Name,
                t.Impact,
                t.Plan,
                t.PlanUpdatedAt,
                t.PlanApprovedBy,
                t.PlanApprovedAt,
                t.StoryPoints,
                t.Status
            })
            .ToListAsync(ct);

        var byProject = new Dictionary<int, List<TaskItem>>(ids.Count);
        foreach (var r in rows)
        {
            if (!byProject.TryGetValue(r.ProjectId, out var list))
            {
                list = [];
                byProject[r.ProjectId] = list;
            }
            list.Add(new TaskItem
            {
                Id = r.Id,
                FeatureId = r.FeatureId,
                ParentTaskId = r.ParentTaskId,
                Name = r.Name,
                Impact = r.Impact,
                Plan = r.Plan,
                PlanUpdatedAt = r.PlanUpdatedAt,
                PlanApprovedBy = r.PlanApprovedBy,
                PlanApprovedAt = r.PlanApprovedAt,
                StoryPoints = r.StoryPoints,
                Status = r.Status
            });
        }

        return byProject;
    }

    internal static bool MatchesPostFilters(TaskQueryItem item, TaskQueryFilter filter, string? rawDescription = null) =>
        MatchesAssignee(item, filter)
        && MatchesClaimedBy(item, filter)
        && MatchesWorkerFilter(item, filter.Worker, filter.ExactMatch, filter.IncludeStaleClaims)
        && MatchesFlags(item, filter)
        && MatchesExternalFilters(item, filter)
        && MatchesSearch(item, filter.Query, rawDescription ?? item.Description);

    private bool MatchesPostFilters(TaskQueryItem item, TaskQueryFilter filter)
    {
        return MatchesAssignee(item, filter)
            && MatchesClaimedBy(item, filter)
            && MatchesWorkerFilter(item, filter.Worker, filter.ExactMatch, filter.IncludeStaleClaims)
            && MatchesFlags(item, filter)
            && MatchesExternalFilters(item, filter)
            && MatchesSearch(item, filter.Query, item.Description);
    }

    private static bool MatchesAssignee(TaskQueryItem item, TaskQueryFilter filter)
    {
        if (filter.UnassignedOnly == true && !string.IsNullOrWhiteSpace(item.Assignee))
            return false;
        if (filter.UnassignedOnly == false && string.IsNullOrWhiteSpace(item.Assignee))
            return false;

        if (!string.IsNullOrWhiteSpace(filter.Assignee))
        {
            if (filter.Assignee.Trim().Equals("unassigned", StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(item.Assignee);
            return MatchesText(item.Assignee, filter.Assignee, filter.ExactMatch);
        }

        return true;
    }

    private static bool MatchesClaimedBy(TaskQueryItem item, TaskQueryFilter filter)
    {
        var hasEligibleClaim = filter.IncludeStaleClaims
            ? !string.IsNullOrWhiteSpace(item.ClaimedBy)
            : item.IsClaimActive;

        if (filter.ClaimedOnly == true && !hasEligibleClaim)
            return false;
        if (filter.ClaimedOnly == false && hasEligibleClaim)
            return false;

        if (!string.IsNullOrWhiteSpace(filter.ClaimedBy))
            return hasEligibleClaim && MatchesText(item.ClaimedBy, filter.ClaimedBy, filter.ExactMatch);

        return true;
    }

    private static bool MatchesWorkerFilter(
        TaskQueryItem item,
        string? worker,
        bool exactMatch,
        bool includeStaleClaims)
    {
        if (string.IsNullOrWhiteSpace(worker))
            return true;

        if (MatchesText(item.Assignee, worker, exactMatch))
            return true;

        var claimEligible = includeStaleClaims
            ? !string.IsNullOrWhiteSpace(item.ClaimedBy)
            : item.IsClaimActive;

        return claimEligible && MatchesText(item.ClaimedBy, worker, exactMatch);
    }

    private static bool MatchesFlags(TaskQueryItem item, TaskQueryFilter filter)
    {
        if (filter.ActiveWorkOnly.HasValue)
        {
            var isActiveWork = item.IsClaimActive || item.Status == nameof(WorkStatus.InProgress);
            if (filter.ActiveWorkOnly.Value != isActiveWork)
                return false;
        }

        if (filter.IsBlocked.HasValue && item.IsBlocked != filter.IsBlocked.Value)
            return false;

        if (filter.Ready.HasValue && (item.Readiness?.IsReady ?? false) != filter.Ready.Value)
            return false;

        if (filter.Estimated.HasValue)
        {
            var isEstimated = item.StoryPoints is >= ProjectVelocityCalculator.MinStoryPoints;
            if (isEstimated != filter.Estimated.Value)
                return false;
        }

        if (filter.PlanApproved.HasValue && (item.Readiness?.IsApproved ?? false) != filter.PlanApproved.Value)
            return false;

        return true;
    }

    private static bool MatchesExternalFilters(TaskQueryItem item, TaskQueryFilter filter)
    {
        if (filter.HasExternalLink.HasValue)
        {
            var hasLinks = item.ExternalLinks.Count > 0;
            if (filter.HasExternalLink.Value != hasLinks)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.ExternalProvider))
        {
            var provider = filter.ExternalProvider.Trim();
            if (!item.ExternalLinks.Any(l => l.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (filter.ExternalNumber is int externalNumber)
        {
            if (!item.ExternalLinks.Any(l => l.ExternalNumber == externalNumber))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.ExternalRepo))
        {
            var repo = filter.ExternalRepo.Trim();
            if (!item.ExternalLinks.Any(l =>
                    $"{l.RepositoryOwner}/{l.RepositoryName}".Equals(repo, StringComparison.OrdinalIgnoreCase)
                    || l.RepositoryName.Equals(repo, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesSearch(TaskQueryItem item, string? query, string? description)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var needle = query.Trim();
        return Contains(item.Name, needle)
            || Contains(item.ExecutiveSummary, needle)
            || Contains(description, needle)
            || Contains(item.FeatureName, needle)
            || Contains(item.ProjectName, needle)
            || Contains(item.Assignee, needle)
            || Contains(item.ClaimedBy, needle);
    }

    private static bool MatchesText(string? value, string? filterValue, bool exactMatch)
    {
        if (string.IsNullOrWhiteSpace(filterValue))
            return true;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var needle = filterValue.Trim();
        var candidate = value.Trim();
        return exactMatch
            ? candidate.Equals(needle, StringComparison.OrdinalIgnoreCase)
            : candidate.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(string? haystack, string needle) =>
        !string.IsNullOrWhiteSpace(haystack)
        && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<int>? ResolveProjectScope(int? projectId, IReadOnlyList<int>? projectIds)
    {
        var ids = new List<int>();
        if (projectId is int single)
        {
            if (single <= 0)
                throw new ValidationException("projectId must be a positive integer.");
            ids.Add(single);
        }

        if (projectIds is { Count: > 0 })
        {
            foreach (var id in projectIds)
            {
                if (id <= 0)
                    throw new ValidationException("All projectIds must be positive integers.");
                if (!ids.Contains(id))
                    ids.Add(id);
            }
        }

        return ids.Count == 0 ? null : ids;
    }

    private static string NormalizeSortBy(string? sortBy)
    {
        if (string.IsNullOrWhiteSpace(sortBy))
            return "updatedAt";

        var trimmed = sortBy.Trim();
        var matched = ValidSortFields.FirstOrDefault(v => v.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        return matched ?? throw new ValidationException(
            $"Invalid sortBy '{sortBy}'. Valid values: {string.Join(", ", ValidSortFields)}.");
    }

    private static bool NormalizeSortDescending(string sortBy, string? sortDir)
    {
        if (string.IsNullOrWhiteSpace(sortDir))
        {
            return sortBy is "updatedAt" or "createdAt" or "priority" or "claimedAt";
        }

        var trimmed = sortDir.Trim().ToLowerInvariant();
        return trimmed switch
        {
            "asc" => false,
            "desc" => true,
            _ => throw new ValidationException($"Invalid sortDir '{sortDir}'. Valid values: asc, desc.")
        };
    }

    private static List<TaskQueryItem> SortItems(IReadOnlyList<TaskQueryItem> items, string sortBy, bool descending)
    {
        IOrderedEnumerable<TaskQueryItem> ordered = (sortBy, descending) switch
        {
            ("createdAt", true) => items.OrderByDescending(t => t.CreatedAt),
            ("createdAt", false) => items.OrderBy(t => t.CreatedAt),
            ("priority", true) => items.OrderByDescending(t => PriorityRank(t.Priority)),
            ("priority", false) => items.OrderBy(t => PriorityRank(t.Priority)),
            ("status", true) => items.OrderByDescending(t => StatusRank(t.Status)),
            ("status", false) => items.OrderBy(t => StatusRank(t.Status)),
            ("completionOrder", true) => items.OrderBy(t => t.CompletionOrder is null ? 1 : 0).ThenByDescending(t => t.CompletionOrder ?? 0),
            ("completionOrder", false) => items.OrderBy(t => t.CompletionOrder is null ? 1 : 0).ThenBy(t => t.CompletionOrder ?? double.MaxValue),
            ("sortOrder", true) => items.OrderByDescending(t => t.SortOrder),
            ("sortOrder", false) => items.OrderBy(t => t.SortOrder),
            ("name", true) => items.OrderByDescending(t => t.Name, StringComparer.OrdinalIgnoreCase),
            ("name", false) => items.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase),
            ("id", true) => items.OrderByDescending(t => t.Id),
            ("id", false) => items.OrderBy(t => t.Id),
            ("claimedAt", true) => items.OrderBy(t => t.ClaimedAt is null ? 1 : 0).ThenByDescending(t => t.ClaimedAt ?? DateTime.MinValue),
            ("claimedAt", false) => items.OrderBy(t => t.ClaimedAt is null ? 1 : 0).ThenBy(t => t.ClaimedAt ?? DateTime.MaxValue),
            ("updatedAt", false) => items.OrderBy(t => t.UpdatedAt),
            _ => items.OrderByDescending(t => t.UpdatedAt)
        };

        return ordered.ThenBy(t => t.Id).ToList();
    }

    private static TaskQuerySummary BuildSummary(IReadOnlyList<TaskQueryItem> items)
    {
        var byStatus = CountStatuses(items);
        var byPriority = Enum.GetNames<TaskPriority>()
            .ToDictionary(name => name, name => items.Count(i => i.Priority == name), StringComparer.Ordinal);

        var byAssignee = CountWorkerGroup(items.Where(i => !string.IsNullOrWhiteSpace(i.Assignee)).Select(i => i.Assignee!));
        var byClaimedBy = CountWorkerGroup(items.Where(i => i.IsClaimActive && !string.IsNullOrWhiteSpace(i.ClaimedBy)).Select(i => i.ClaimedBy!));

        return new TaskQuerySummary(
            ByStatus: byStatus,
            ByPriority: byPriority,
            ByAssignee: byAssignee,
            ByClaimedBy: byClaimedBy,
            TotalActiveClaims: items.Count(i => i.IsClaimActive),
            TotalStaleClaims: items.Count(i => i.IsClaimStale),
            TotalUnassigned: items.Count(i => string.IsNullOrWhiteSpace(i.Assignee)),
            TotalBlocked: items.Count(i => i.IsBlocked),
            UnreadyCount: items.Count(i => i.Readiness is { IsReady: false }),
            UnestimatedCount: items.Count(i => i.StoryPoints is null));
    }

    private static TaskQueryResult EmptyQueryResult(DateTime now, int limit, int offset) => new(
        GeneratedAtUtc: now,
        Total: 0,
        Returned: 0,
        Limit: limit,
        Offset: offset,
        HasMore: false,
        Summary: BuildSummary([]),
        Items: []);

    private static Dictionary<string, int> CountStatuses(IReadOnlyList<TaskQueryItem> items) =>
        Enum.GetNames<WorkStatus>()
            .ToDictionary(name => name, name => items.Count(i => i.Status == name), StringComparer.Ordinal);

    private static Dictionary<string, int> CountWorkerGroup(IEnumerable<string> values)
    {
        var canonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in values)
        {
            var trimmed = raw.Trim();
            if (!canonical.TryGetValue(trimmed, out var display))
            {
                display = trimmed;
                canonical[trimmed] = display;
            }
            counts[display] = counts.GetValueOrDefault(display) + 1;
        }

        return counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    }

    private static void RegisterWorker(Dictionary<string, string> canonicalWorkers, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return;
        var trimmed = candidate.Trim();
        canonicalWorkers.TryAdd(trimmed, trimmed);
    }

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();

    private static int StatusRank(string status) => status switch
    {
        nameof(WorkStatus.InProgress) => 0,
        nameof(WorkStatus.Review) => 1,
        nameof(WorkStatus.Todo) => 2,
        nameof(WorkStatus.Backlog) => 3,
        nameof(WorkStatus.Done) => 4,
        _ => 5
    };

    private static int PriorityRank(string priority) => priority switch
    {
        nameof(TaskPriority.Critical) => 3,
        nameof(TaskPriority.High) => 2,
        nameof(TaskPriority.Medium) => 1,
        nameof(TaskPriority.Low) => 0,
        _ => -1
    };
}
