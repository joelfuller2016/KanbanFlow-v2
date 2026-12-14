namespace KanbanFlow.Models;

/// <summary>
/// Dependency-aware execution/completion ordering helpers for <see cref="TaskItem"/>,
/// intentionally decoupled from Kanban board <see cref="TaskItem.SortOrder"/>.
/// </summary>
public static class TaskCompletionOrdering
{
    private readonly record struct RankKey(
        int ExplicitBucket,
        double CompletionRank,
        int FeatureSortOrder,
        double SortOrder,
        int Id) : IComparable<RankKey>
    {
        public int CompareTo(RankKey other)
        {
            var c = ExplicitBucket.CompareTo(other.ExplicitBucket);
            if (c != 0) return c;

            c = CompletionRank.CompareTo(other.CompletionRank);
            if (c != 0) return c;

            c = FeatureSortOrder.CompareTo(other.FeatureSortOrder);
            if (c != 0) return c;

            c = SortOrder.CompareTo(other.SortOrder);
            return c != 0 ? c : Id.CompareTo(other.Id);
        }
    }

    /// <summary>
    /// Effective numeric rank used when sorting by completion order: prefers finite
    /// <see cref="TaskItem.CompletionOrder"/> and falls back to <see cref="TaskOrdering.EffectiveRank(TaskItem)"/>.
    /// </summary>
    public static double EffectiveCompletionRank(TaskItem task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.CompletionOrder is { } explicitRank && double.IsFinite(explicitRank))
            return explicitRank;

        return TaskOrdering.EffectiveRank(task);
    }

    /// <summary>
    /// Orders all tasks in a project in dependency-valid execution order using Kahn's topological
    /// sort, prioritizing ready tasks by explicit <see cref="TaskItem.CompletionOrder"/> first and
    /// falling back to feature rank, board <see cref="TaskItem.SortOrder"/>, and task ID.
    /// </summary>
    public static IReadOnlyList<TaskItem> OrderProject(IReadOnlyCollection<TaskItem> projectTasks)
    {
        ArgumentNullException.ThrowIfNull(projectTasks);
        if (projectTasks.Count == 0)
            return [];

        var byId = new Dictionary<int, TaskItem>(projectTasks.Count);
        foreach (var task in projectTasks)
        {
            byId[task.Id] = task;
        }

        var inDegree = new Dictionary<int, int>(byId.Count);
        var dependents = new Dictionary<int, List<int>>(byId.Count);
        foreach (var task in byId.Values)
        {
            inDegree[task.Id] = 0;
            dependents[task.Id] = [];
        }

        foreach (var task in byId.Values)
        {
            if (task.Dependencies is null || task.Dependencies.Count == 0)
                continue;

            var seenBlockers = new HashSet<int>();
            foreach (var dep in task.Dependencies)
            {
                var blockerId = dep.DependsOnTaskItemId;
                if (blockerId == task.Id || !byId.ContainsKey(blockerId) || !seenBlockers.Add(blockerId))
                    continue;

                inDegree[task.Id]++;
                dependents[blockerId].Add(task.Id);
            }
        }

        var ready = new PriorityQueue<TaskItem, RankKey>(byId.Count);
        foreach (var task in byId.Values)
        {
            if (inDegree[task.Id] == 0)
                ready.Enqueue(task, KeyOf(task));
        }

        var ordered = new List<TaskItem>(byId.Count);
        var emitted = new HashSet<int>(byId.Count);

        while (ready.Count > 0)
        {
            var next = ready.Dequeue();
            if (!emitted.Add(next.Id))
                continue;

            ordered.Add(next);
            foreach (var dependentId in dependents[next.Id])
            {
                inDegree[dependentId]--;
                if (inDegree[dependentId] == 0)
                    ready.Enqueue(byId[dependentId], KeyOf(byId[dependentId]));
            }
        }

        // If a historical DB has a cycle, append remaining tasks deterministically instead of dropping them.
        if (ordered.Count < byId.Count)
        {
            var remaining = byId.Values
                .Where(t => !emitted.Contains(t.Id))
                .OrderBy(KeyOf);
            ordered.AddRange(remaining);
        }

        return ordered;
    }

    /// <summary>
    /// Computes 1-based project-wide completion ranks (<c>1..N</c>) keyed by <see cref="TaskItem.Id"/>
    /// over top-level project milestones (tasks without a <see cref="TaskItem.ParentTaskId"/>).
    /// </summary>
    public static Dictionary<int, int> ComputeRanks(IReadOnlyCollection<TaskItem> projectTasks)
    {
        ArgumentNullException.ThrowIfNull(projectTasks);
        var topLevelTasks = projectTasks.Where(t => t.ParentTaskId is null).ToList();
        var ordered = OrderProject(topLevelTasks);
        var ranks = new Dictionary<int, int>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            ranks[ordered[i].Id] = i + 1;
        }

        return ranks;
    }

    /// <summary>
    /// Orders a subset of tasks (such as one feature's outline items or one board column)
    /// using precomputed project-wide completion ranks.
    /// </summary>
    public static IOrderedEnumerable<TaskItem> OrderTasks(
        IEnumerable<TaskItem> tasks,
        IReadOnlyDictionary<int, int>? projectRanks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return tasks
            .OrderBy(t => projectRanks is not null && projectRanks.TryGetValue(t.Id, out var r) ? r : int.MaxValue)
            .ThenBy(t => t.CompletionOrder.HasValue && double.IsFinite(t.CompletionOrder.Value) ? 0 : 1)
            .ThenBy(EffectiveCompletionRank)
            .ThenBy(t => t.SortOrder)
            .ThenBy(t => t.Id);
    }

    private static RankKey KeyOf(TaskItem task)
    {
        var hasExplicit = task.CompletionOrder is { } c && double.IsFinite(c);
        return new RankKey(
            ExplicitBucket: hasExplicit ? 0 : 1,
            CompletionRank: EffectiveCompletionRank(task),
            FeatureSortOrder: task.Feature?.SortOrder ?? 0,
            SortOrder: double.IsFinite(task.SortOrder) ? task.SortOrder : double.MaxValue,
            Id: task.Id);
    }
}
