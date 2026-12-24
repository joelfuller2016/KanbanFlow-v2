using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>
/// Advisory drift diagnostics indicating whether verified work (completed criteria or verification
/// comments) predates the latest <see cref="TaskItem.PlanUpdatedAt"/>, or whether the plan cites
/// out-of-range <c>AC-N</c> codes.
/// </summary>
public sealed record PlanDriftResult(
    bool IsStale,
    IReadOnlyList<int> StaleCompletedCriterionIds,
    bool VerificationBeforePlanUpdate,
    IReadOnlyList<string> InvalidCriterionRefs);

/// <summary>Outcome of a single Definition-of-Ready check on a task.</summary>
public sealed record ReadinessCheckResult(
    string Key,
    string Label,
    bool Passed,
    bool InheritedFromParent,
    string Detail);

/// <summary>Full Definition-of-Ready evaluation for a task under a project's <see cref="ReadinessPolicy"/>.</summary>
public sealed record TaskReadinessResult(
    // Named, not numbered, in every REST and MCP payload, matching the top-level refusal "policy".
    [property: JsonConverter(typeof(JsonStringEnumConverter<ReadinessPolicy>))] ReadinessPolicy Policy,
    bool IsReady,
    bool IsApproved,
    bool NeedsApproval,
    int UnmetCount,
    IReadOnlyList<string> Missing,
    IReadOnlyList<ReadinessCheckResult> Checks,
    PlanDriftResult PlanDrift);

/// <summary>Acceptance criterion paired with its canonical computed <c>AC-N</c> label.</summary>
public sealed record NumberedAcceptanceCriterion(
    AcceptanceCriterion Criterion,
    string Code,
    int Index);

/// <summary>
/// Pure, DB-free, cycle-safe Definition-of-Ready evaluator, <c>AC-N</c> numbering helper, and
/// plan-drift detector. Mirrors <see cref="ProjectVelocityCalculator"/> so REST, MCP, Blazor UI,
/// exports, and <see cref="TaskService.GateStartTransitionAsync"/> share one implementation.
/// </summary>
public static class TaskReadinessEvaluator
{
    private static readonly ReadinessCheckResult UnfinishedDependency = new(
        "dependencies", "Dependencies", false, false, "Complete the dependency blockers before starting this task.");

    // Context endpoints read the edges separately from the task graph.
    internal static TaskReadinessResult? WithBlockers(TaskReadinessResult? result, bool blocked) =>
        !blocked || result is null || result.Missing.Contains(UnfinishedDependency.Key) ? result
        : result with
        {
            IsReady = false,
            UnmetCount = result.UnmetCount + 1,
            Missing = [.. result.Missing, UnfinishedDependency.Key],
            Checks = [.. result.Checks, UnfinishedDependency]
        };

    private static readonly Regex CriterionTokenRegex = new(
        @"\bAC-(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Orders criteria by <c>(SortOrder, Id)</c> and assigns canonical 1-based <c>AC-1 .. AC-N</c> codes.
    /// </summary>
    public static IReadOnlyList<NumberedAcceptanceCriterion> NumberCriteria(IEnumerable<AcceptanceCriterion>? criteria)
    {
        if (criteria is null)
            return [];

        return criteria
            .Where(c => c is not null)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Id)
            .Select((c, idx) => new NumberedAcceptanceCriterion(c, $"AC-{idx + 1}", idx + 1))
            .ToList();
    }

    /// <summary>Builds a lookup from <see cref="AcceptanceCriterion.Id"/> to its <c>AC-N</c> code.</summary>
    public static Dictionary<int, string> BuildCriterionCodeMap(IEnumerable<AcceptanceCriterion>? criteria)
    {
        var numbered = NumberCriteria(criteria);
        var map = new Dictionary<int, string>(numbered.Count);
        foreach (var item in numbered)
        {
            if (item.Criterion.Id > 0)
                map[item.Criterion.Id] = item.Code;
        }
        return map;
    }

    /// <summary>
    /// Extracts <c>AC-N</c> references from <paramref name="plan"/> and identifies any references
    /// outside <c>1..criteriaCount</c>.
    /// </summary>
    public static (IReadOnlyList<string> ReferencedCodes, IReadOnlyList<string> InvalidCriterionRefs) ParsePlanCriterionRefs(
        string? plan,
        int criteriaCount)
    {
        if (string.IsNullOrWhiteSpace(plan))
            return ([], []);

        var referenced = new List<string>();
        var invalid = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in CriterionTokenRegex.Matches(plan))
        {
            var rawDigits = match.Groups[1].Value;
            var validInt = int.TryParse(rawDigits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num);
            var code = validInt ? $"AC-{num}" : $"AC-{rawDigits}";

            if (!seen.Add(code))
                continue;

            referenced.Add(code);
            if (!validInt || num < 1 || num > criteriaCount)
                invalid.Add(code);
        }

        return (referenced, invalid);
    }

    /// <summary>Prefix of the audit comment written when work starts despite unmet readiness.</summary>
    public const string ReadinessOverrideCommentPrefix = "[Readiness Override]";

    /// <summary>Prefix of the audit comment written when a task is marked Done despite unmet criteria.</summary>
    public const string DoneOverrideCommentPrefix = "Definition of Done overridden:";

    // Override audit records are Verification comments by contract, but they record a bypass,
    // not verified work, so they never count as verification that predates the plan.
    private static bool IsOverrideAuditRecord(TaskComment comment) =>
        comment.Text.StartsWith(ReadinessOverrideCommentPrefix, StringComparison.Ordinal)
        || comment.Text.StartsWith(DoneOverrideCommentPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Detects plan drift: completed criteria updated before <see cref="TaskItem.PlanUpdatedAt"/>,
    /// <see cref="CommentType.Verification"/> comments (other than override audit records) logged before <see cref="TaskItem.PlanUpdatedAt"/>,
    /// and out-of-range <c>AC-N</c> tokens inside <see cref="TaskItem.Plan"/>.
    /// </summary>
    public static PlanDriftResult EvaluatePlanDrift(
        TaskItem task,
        IReadOnlyList<AcceptanceCriterion> orderedCriteria,
        IEnumerable<TaskComment>? comments = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(orderedCriteria);

        var staleIds = new List<int>();
        var verificationBeforePlanUpdate = false;

        if (task.PlanUpdatedAt is DateTime planUpdatedAt)
        {
            foreach (var c in orderedCriteria)
            {
                if (c.Completed && c.UpdatedAt < planUpdatedAt)
                    staleIds.Add(c.Id);
            }

            var commentList = comments ?? task.Comments;
            if (commentList is not null)
            {
                verificationBeforePlanUpdate = commentList.Any(cm =>
                    cm.Type == CommentType.Verification && cm.CreatedAt < planUpdatedAt && !IsOverrideAuditRecord(cm));
            }
        }

        var (_, invalidRefs) = ParsePlanCriterionRefs(task.Plan, orderedCriteria.Count);
        var isStale = staleIds.Count > 0 || verificationBeforePlanUpdate;

        return new PlanDriftResult(isStale, staleIds, verificationBeforePlanUpdate, invalidRefs);
    }

    /// <summary>
    /// Evaluates readiness for every task in <paramref name="projectTasks"/> with cycle-safe parent
    /// inheritance and child effort rollups.
    /// </summary>
    public static Dictionary<int, TaskReadinessResult> EvaluateProject(
        ReadinessPolicy policy,
        IReadOnlyCollection<TaskItem>? projectTasks)
    {
        if (projectTasks is null || projectTasks.Count == 0)
            return [];

        var (byId, childrenByParent) = BuildGraph(projectTasks);
        var results = new Dictionary<int, TaskReadinessResult>(byId.Count);
        foreach (var task in projectTasks)
        {
            if (task is null) continue;
            results[task.Id] = EvaluateCore(task, policy, byId, childrenByParent, criteriaOverride: null, commentsOverride: null);
        }
        return results;
    }

    /// <summary>
    /// Evaluates readiness for a single <paramref name="task"/>. When <paramref name="projectTasks"/>
    /// is provided, ancestor inheritance and child effort rollups resolve across the supplied graph
    /// (with <paramref name="task"/> taking precedence over any stale copy with the same Id).
    /// </summary>
    public static TaskReadinessResult Evaluate(
        TaskItem task,
        ReadinessPolicy policy,
        IReadOnlyCollection<TaskItem>? projectTasks = null,
        IReadOnlyCollection<AcceptanceCriterion>? criteria = null,
        IReadOnlyCollection<TaskComment>? comments = null)
    {
        ArgumentNullException.ThrowIfNull(task);

        Dictionary<int, TaskItem> byId;
        Dictionary<int, List<TaskItem>> childrenByParent;

        if (projectTasks is { Count: > 0 })
        {
            (byId, childrenByParent) = BuildGraph(projectTasks, task);
        }
        else
        {
            byId = new Dictionary<int, TaskItem>();
            childrenByParent = new Dictionary<int, List<TaskItem>>();

            if (task.Id != 0)
                byId[task.Id] = task;

            var visitedAncestors = new HashSet<int>();
            if (task.Id != 0) visitedAncestors.Add(task.Id);
            var parentCursor = task.ParentTask;
            while (parentCursor is not null)
            {
                if (parentCursor.Id != 0 && !visitedAncestors.Add(parentCursor.Id))
                    break;
                if (parentCursor.Id != 0)
                    byId.TryAdd(parentCursor.Id, parentCursor);
                parentCursor = parentCursor.ParentTask;
            }

            if (task.Id != 0 && task.ChildTasks is { Count: > 0 })
            {
                var visitedKids = new HashSet<int> { task.Id };
                CollectNavigationDescendants(task, visitedKids, byId, childrenByParent);
            }
        }

        return EvaluateCore(task, policy, byId, childrenByParent, criteria, comments);
    }

    /// <summary>
    /// A project hierarchy indexed once, so a query that evaluates many tasks of one project reuses a
    /// single graph instead of rebuilding it for every task (which is O(N²) for a project-wide query).
    /// </summary>
    public sealed class ProjectGraph
    {
        internal ProjectGraph(IReadOnlyCollection<TaskItem> projectTasks) => (ById, ChildrenByParent) = BuildGraph(projectTasks);

        internal Dictionary<int, TaskItem> ById { get; }
        internal Dictionary<int, List<TaskItem>> ChildrenByParent { get; }
    }

    /// <summary>Indexes <paramref name="projectTasks"/> for <see cref="EvaluateInGraph"/>; null when there is no hierarchy.</summary>
    public static ProjectGraph? IndexProject(IReadOnlyCollection<TaskItem>? projectTasks) =>
        projectTasks is { Count: > 0 } ? new ProjectGraph(projectTasks) : null;

    /// <summary>
    /// Evaluates <paramref name="task"/> against a graph built once by <see cref="IndexProject"/>. Gives the
    /// same result as <c>Evaluate(task, policy, projectTasks)</c> over the same hierarchy: evaluation reads
    /// the task's own instance, and only its ancestors and descendants from the graph, so the per-call
    /// overlay of <paramref name="task"/> onto the graph is not needed. A null graph falls back to the task's
    /// navigation properties, as <c>Evaluate</c> does without a hierarchy.
    /// </summary>
    public static TaskReadinessResult EvaluateInGraph(TaskItem task, ReadinessPolicy policy, ProjectGraph? graph)
    {
        ArgumentNullException.ThrowIfNull(task);
        return graph is null
            ? Evaluate(task, policy)
            : EvaluateCore(task, policy, graph.ById, graph.ChildrenByParent, criteriaOverride: null, commentsOverride: null);
    }

    private static void CollectNavigationDescendants(
        TaskItem parent,
        HashSet<int> visited,
        Dictionary<int, TaskItem> byId,
        Dictionary<int, List<TaskItem>> childrenByParent)
    {
        if (parent.ChildTasks is not { Count: > 0 })
            return;

        var list = new List<TaskItem>(parent.ChildTasks.Count);
        foreach (var child in parent.ChildTasks)
        {
            if (child is null || child.Id == parent.Id)
                continue;
            list.Add(child);
            if (child.Id != 0 && visited.Add(child.Id))
            {
                byId.TryAdd(child.Id, child);
                CollectNavigationDescendants(child, visited, byId, childrenByParent);
            }
        }
        if (list.Count > 0)
            childrenByParent[parent.Id] = list;
    }

    private static (Dictionary<int, TaskItem> ById, Dictionary<int, List<TaskItem>> ChildrenByParent) BuildGraph(
        IReadOnlyCollection<TaskItem> projectTasks,
        TaskItem? overlayTask = null)
    {
        var byId = new Dictionary<int, TaskItem>(projectTasks.Count + 1);
        foreach (var t in projectTasks)
        {
            if (t is null) continue;
            byId[t.Id] = t;
        }
        if (overlayTask is not null && overlayTask.Id != 0)
            byId[overlayTask.Id] = overlayTask;

        var childrenByParent = new Dictionary<int, List<TaskItem>>();
        foreach (var t in byId.Values)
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

        return (byId, childrenByParent);
    }

    private static TaskReadinessResult EvaluateCore(
        TaskItem task,
        ReadinessPolicy policy,
        IReadOnlyDictionary<int, TaskItem> byId,
        IReadOnlyDictionary<int, List<TaskItem>> childrenByParent,
        IReadOnlyCollection<AcceptanceCriterion>? criteriaOverride,
        IReadOnlyCollection<TaskComment>? commentsOverride)
    {
        // 1. Impact (own or inherited from nearest non-empty ancestor)
        var (impactSource, impactInherited) = ResolveTextOrInherited(task, byId, static t => t.Impact);
        var hasImpact = impactSource is not null;
        var impactDetail = hasImpact
            ? (impactInherited ? $"Inherited from parent task #{impactSource!.Id}." : "Impact statement provided.")
            : "Add an Impact statement explaining who benefits, blast radius, and why now.";

        // 2. Plan (own or inherited from nearest non-empty ancestor)
        var (planSource, planInherited) = ResolveTextOrInherited(task, byId, static t => t.Plan);
        var hasPlan = planSource is not null;
        var planDetail = hasPlan
            ? (planInherited ? $"Inherited from parent task #{planSource!.Id}." : "Implementation plan provided.")
            : "Add a step-by-step Plan mapped to acceptance criteria (AC-1..N).";

        // 3. Effort (own >= 3, or parent with all child tasks sized)
        var activeEffortWalk = new HashSet<int>();
        var hasOwnEffort = task.StoryPoints is >= ProjectVelocityCalculator.MinStoryPoints;
        var hasChildTasks = task.Id != 0
            && childrenByParent.TryGetValue(task.Id, out var directChildren)
            && directChildren.Count > 0;
        var hasEffort = hasOwnEffort || (hasChildTasks && HasEstimatedEffort(task, byId, childrenByParent, activeEffortWalk));
        var effortDetail = hasOwnEffort
            ? $"{task.StoryPoints!.Value} story points."
            : hasEffort
                ? "Effort rolled up from sized child tasks."
                : $"Set Story Points ({ProjectVelocityCalculator.MinStoryPoints}+) or size all child tasks.";

        // 4. Acceptance Criteria (always own criteria, never inherited)
        var orderedCriteria = NumberCriteria(criteriaOverride ?? task.AcceptanceCriteria)
            .Select(n => n.Criterion)
            .ToList();
        var hasCriteria = orderedCriteria.Count >= 1;
        var criteriaDetail = hasCriteria
            ? $"{orderedCriteria.Count} acceptance {(orderedCriteria.Count == 1 ? "criterion" : "criteria")} defined."
            : "Add at least one acceptance criterion.";

        // 5. Plan approval (from effective plan owner: self if own Plan is set, else inherited plan ancestor)
        var isApproved = planSource is not null
            && planSource.PlanApprovedAt.HasValue
            && (!planSource.PlanUpdatedAt.HasValue || planSource.PlanApprovedAt.Value >= planSource.PlanUpdatedAt.Value);
        var needsApproval = policy == ReadinessPolicy.EnforceWithApproval && !isApproved;

        var checks = new List<ReadinessCheckResult>(5)
        {
            new("impact", "Impact", hasImpact, impactInherited, impactDetail),
            new("plan", "Plan", hasPlan, planInherited, planDetail),
            new("effort", "Effort", hasEffort, InheritedFromParent: false, effortDetail),
            new("acceptance_criteria", "Acceptance Criteria", hasCriteria, InheritedFromParent: false, criteriaDetail)
        };

        if (policy == ReadinessPolicy.EnforceWithApproval)
        {
            var approvalInherited = isApproved && planSource!.Id != task.Id;
            var approvalDetail = isApproved
                ? (approvalInherited
                    ? $"Parent plan approved by {planSource!.PlanApprovedBy ?? "Reviewer"}."
                    : $"Approved by {planSource!.PlanApprovedBy ?? "Reviewer"}.")
                : hasPlan
                    ? "Plan revision requires approval before starting work."
                    : "Save and approve a Plan before starting work.";

            checks.Add(new("plan_approval", "Plan Approval", isApproved, approvalInherited, approvalDetail));
        }

        // A blocker in Review still holds up work. Treat unresolved targets as unfinished.
        if (task.Dependencies.Any(d => d.DependsOnTaskItem?.Status != WorkStatus.Done))
            checks.Add(UnfinishedDependency);

        var missing = checks.Where(c => !c.Passed).Select(c => c.Key).ToList();
        var isReady = missing.Count == 0;
        var drift = EvaluatePlanDrift(task, orderedCriteria, commentsOverride);

        return new TaskReadinessResult(
            Policy: policy,
            IsReady: isReady,
            IsApproved: isApproved,
            NeedsApproval: needsApproval,
            UnmetCount: missing.Count,
            Missing: missing,
            Checks: checks,
            PlanDrift: drift);
    }

    private static (TaskItem? Source, bool Inherited) ResolveTextOrInherited(
        TaskItem task,
        IReadOnlyDictionary<int, TaskItem> byId,
        Func<TaskItem, string?> selector)
    {
        if (!string.IsNullOrWhiteSpace(selector(task)))
            return (task, false);

        if (task.ParentTaskId is not int parentId)
            return (null, false);

        var visited = new HashSet<int>();
        if (task.Id != 0)
            visited.Add(task.Id);

        int? cursorId = parentId;
        TaskItem? cursorNav = task.ParentTask;

        while (cursorId is int id)
        {
            if (!visited.Add(id))
                break;

            TaskItem? parent = null;
            if (!byId.TryGetValue(id, out parent))
            {
                if (cursorNav is not null && cursorNav.Id == id)
                    parent = cursorNav;
                else
                    break;
            }

            if (!string.IsNullOrWhiteSpace(selector(parent)))
                return (parent, true);

            cursorId = parent.ParentTaskId;
            cursorNav = parent.ParentTask;
        }

        return (null, false);
    }

    private static bool HasEstimatedEffort(
        TaskItem node,
        IReadOnlyDictionary<int, TaskItem> byId,
        IReadOnlyDictionary<int, List<TaskItem>> childrenByParent,
        HashSet<int> active)
    {
        if (node.StoryPoints is >= ProjectVelocityCalculator.MinStoryPoints)
            return true;

        if (node.Id == 0 || !childrenByParent.TryGetValue(node.Id, out var kids) || kids.Count == 0)
            return false;

        if (!active.Add(node.Id))
            return false;

        try
        {
            foreach (var kid in kids)
            {
                if (!HasEstimatedEffort(kid, byId, childrenByParent, active))
                    return false;
            }
            return true;
        }
        finally
        {
            active.Remove(node.Id);
        }
    }
}
