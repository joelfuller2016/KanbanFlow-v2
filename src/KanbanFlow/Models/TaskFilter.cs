using Microsoft.AspNetCore.WebUtilities;

namespace KanbanFlow.Models;

/// <summary>
/// The board filter bar's state, as one immutable value (#112).
/// </summary>
/// <remarks>
/// Deliberately a plain value type with no Blazor, EF or HTTP dependency: it is the argument to the
/// pure <see cref="TaskFilter.Matches"/> predicate, which is what makes the combination logic
/// unit-testable without a browser or a database.
///
/// It also owns its own query-string encoding, because the URL is the ONLY persistence this filter
/// has (a reload must restore the exact view) and a round-trip that splits its two halves across two
/// files drifts the first time a field is added. <see cref="FromQuery"/> restores every field of a
/// state that <see cref="ToQuery"/> wrote, and <c>TaskFilterTests</c> asserts that — in that
/// direction only. The reverse is deliberately NOT an identity: <c>FromQuery</c> is lenient (it
/// accepts <c>?priority=high</c>, repeated keys, unknown keys and untrimmed values) precisely so a
/// hand-edited link still works, and <c>ToQuery</c> re-emits the one canonical spelling.
/// </remarks>
/// <summary>Dependency readiness filter for board tasks.</summary>
public enum BlockedFilterMode
{
    All = 0,
    Ready = 1,
    Blocked = 2,
}

/// <summary>Hierarchical feature/area option shown in the board filter dropdown.</summary>
/// <param name="Id">The feature database identifier.</param>
/// <param name="DisplayName">Indented hierarchy label suitable for an HTML option element.</param>
public sealed record FeatureFilterOption(int Id, string DisplayName);

public sealed record TaskFilterState
{
    /// <summary>The empty filter: matches every task. <see cref="IsActive"/> is <c>false</c>.</summary>
    public static readonly TaskFilterState Empty = new();

    /// <summary>Priorities to keep. EMPTY means "no priority constraint", never "match nothing".</summary>
    public IReadOnlyCollection<TaskPriority> Priorities { get; init; } = [];

    /// <summary>Case-insensitive substring over <see cref="TaskItem.Assignee"/>.</summary>
    public string? Assignee { get; init; }

    /// <summary>Case-insensitive substring over <see cref="TaskItem.ClaimedBy"/>.</summary>
    public string? ClaimedBy { get; init; }

    /// <summary>Case-insensitive substring over <see cref="TaskItem.Name"/> OR <see cref="TaskItem.Description"/>.</summary>
    public string? Search { get; init; }

    /// <summary>Optional Feature/Area filter; when set, matches that feature and its descendant sub-features.</summary>
    public int? FeatureId { get; init; }

    /// <summary>Filter by dependency and Fleet readiness.</summary>
    public BlockedFilterMode Blocked { get; init; } = BlockedFilterMode.All;

    /// <summary>Hide <see cref="WorkStatus.Done"/> tasks. Off by default — the Done column is real work.</summary>
    public bool HideDone { get; init; }

    /// <summary>Show nested child subtasks (<see cref="TaskItem.ParentTaskId"/> != null) on the Kanban board. Off by default.</summary>
    public bool ShowSubtasks { get; init; }

    /// <summary>
    /// Whether anything is actually narrowing the board. Drives the "no tasks match these filters"
    /// empty state, which must stay distinguishable from "this column is genuinely empty".
    /// </summary>
    public bool IsActive =>
        Priorities.Count > 0
        || FeatureId.HasValue
        || Blocked != BlockedFilterMode.All
        || !string.IsNullOrWhiteSpace(Assignee)
        || !string.IsNullOrWhiteSpace(ClaimedBy)
        || !string.IsNullOrWhiteSpace(Search)
        || HideDone;

    // ── Value equality ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Hand-written because the compiler-generated record equality compares
    /// <see cref="Priorities"/> by REFERENCE — <c>EqualityComparer&lt;IReadOnlyCollection&lt;T&gt;&gt;.Default</c>
    /// on a List is reference equality — so two filters describing the identical view would compare
    /// unequal, and even <c>Empty == new TaskFilterState()</c> would be false. A record that advertises
    /// value semantics and does not have them is a trap for the first caller that trusts it.
    /// Priorities compare as a SET (order-insensitive), matching how the predicate reads them.
    /// </summary>
    public bool Equals(TaskFilterState? other) =>
        other is not null
        && HideDone == other.HideDone
        && ShowSubtasks == other.ShowSubtasks
        && FeatureId == other.FeatureId
        && Blocked == other.Blocked
        && string.Equals(Assignee, other.Assignee, StringComparison.Ordinal)
        && string.Equals(ClaimedBy, other.ClaimedBy, StringComparison.Ordinal)
        && string.Equals(Search, other.Search, StringComparison.Ordinal)
        && Priorities.Count == other.Priorities.Count
        && Priorities.All(other.Priorities.Contains);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        // Order-insensitive over Priorities (XOR of one bit per member), to match Equals.
        var priorityBits = 0;
        foreach (var priority in Priorities)
        {
            priorityBits ^= 1 << (int)priority;
        }

        return HashCode.Combine(Assignee, ClaimedBy, Search, HideDone, ShowSubtasks, priorityBits, FeatureId, Blocked);
    }

    // ── URL round-trip ───────────────────────────────────────────────────────────────────────────

    /// <summary>Query-string key for <see cref="Search"/>.</summary>
    public const string SearchKey = "q";

    /// <summary>Query-string key for <see cref="Priorities"/> (comma-separated ENUM NAMES).</summary>
    public const string PriorityKey = "priority";

    /// <summary>Query-string key for <see cref="Assignee"/>.</summary>
    public const string AssigneeKey = "assignee";

    /// <summary>Query-string key for <see cref="ClaimedBy"/>.</summary>
    public const string ClaimedByKey = "claimedBy";

    /// <summary>Query-string key for <see cref="HideDone"/>.</summary>
    public const string HideDoneKey = "hideDone";

    /// <summary>Query-string key for <see cref="FeatureId"/>.</summary>
    public const string FeatureKey = "feature";

    /// <summary>Query-string key for <see cref="Blocked"/>.</summary>
    public const string BlockedKey = "blocked";

    /// <summary>Query-string key for <see cref="ShowSubtasks"/>.</summary>
    public const string ShowSubtasksKey = "showSubtasks";

    /// <summary>
    /// Render this state as a query string (leading <c>?</c>, or <see cref="string.Empty"/> when the
    /// filter is empty) with every value URL-escaped.
    /// </summary>
    /// <remarks>
    /// Priorities are emitted in declaration order rather than click order so the URL of a given
    /// view is stable — otherwise picking High-then-Low and Low-then-High produce two different
    /// "shareable" links to the identical board.
    /// </remarks>
    public string ToQuery()
    {
        var parts = new List<KeyValuePair<string, string?>>();

        if (!string.IsNullOrWhiteSpace(Search))
            parts.Add(new(SearchKey, Search.Trim()));

        if (Priorities.Count > 0)
        {
            var ordered = Enum.GetValues<TaskPriority>().Where(Priorities.Contains).Select(p => p.ToString());
            parts.Add(new(PriorityKey, string.Join(',', ordered)));
        }

        if (FeatureId is > 0)
            parts.Add(new(FeatureKey, FeatureId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        if (!string.IsNullOrWhiteSpace(Assignee))
            parts.Add(new(AssigneeKey, Assignee.Trim()));

        if (!string.IsNullOrWhiteSpace(ClaimedBy))
            parts.Add(new(ClaimedByKey, ClaimedBy.Trim()));

        if (Blocked != BlockedFilterMode.All)
            parts.Add(new(BlockedKey, Blocked.ToString().ToLowerInvariant()));

        if (HideDone)
            parts.Add(new(HideDoneKey, "true"));

        if (ShowSubtasks)
            parts.Add(new(ShowSubtasksKey, "true"));

        return parts.Count == 0 ? string.Empty : QueryHelpers.AddQueryString(string.Empty, parts);
    }

    /// <summary>
    /// Parse a filter out of a URL (absolute or relative). Unknown keys, unparseable priority names
    /// and a malformed query are all IGNORED rather than thrown: a hand-edited or truncated link
    /// must degrade to a usable board, never to an error page.
    /// </summary>
    public static TaskFilterState FromUri(string uri)
    {
        var queryStart = uri.IndexOf('?');
        return FromQuery(queryStart < 0 ? string.Empty : uri[queryStart..]);
    }

    /// <summary>Parse a filter out of a query string (with or without the leading <c>?</c>).</summary>
    public static TaskFilterState FromQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Empty;

        var parsed = QueryHelpers.ParseQuery(query);

        var priorities = new List<TaskPriority>();
        if (parsed.TryGetValue(PriorityKey, out var priorityValues))
        {
            // Accept repeats (?priority=Low&priority=High) as well as one comma-separated value,
            // since both shapes are things a human hand-editing the URL will produce.
            foreach (var token in priorityValues
                         .SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            {
                // TryParse alone accepts numeric strings like "999" (any in-range int), so pair it
                // with IsDefined — the same guard the task API uses on its enum edges.
                if (Enum.TryParse<TaskPriority>(token, ignoreCase: true, out var priority)
                    && Enum.IsDefined(priority)
                    && !priorities.Contains(priority))
                {
                    priorities.Add(priority);
                }
            }
        }

        var featureRaw = Single(parsed, FeatureKey);
        int? featureId = int.TryParse(featureRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedFeatureId) && parsedFeatureId > 0
            ? parsedFeatureId
            : null;

        var blockedRaw = Single(parsed, BlockedKey);
        var blocked = Enum.TryParse<BlockedFilterMode>(blockedRaw, ignoreCase: true, out var parsedBlocked) && Enum.IsDefined(parsedBlocked)
            ? parsedBlocked
            : BlockedFilterMode.All;

        return new TaskFilterState
        {
            Search = Single(parsed, SearchKey),
            Priorities = priorities,
            FeatureId = featureId,
            Assignee = Single(parsed, AssigneeKey),
            ClaimedBy = Single(parsed, ClaimedByKey),
            Blocked = blocked,
            HideDone = string.Equals(Single(parsed, HideDoneKey), "true", StringComparison.OrdinalIgnoreCase),
            ShowSubtasks = string.Equals(Single(parsed, ShowSubtasksKey), "true", StringComparison.OrdinalIgnoreCase),
        };

        static string? Single(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> parsed, string key)
        {
            if (!parsed.TryGetValue(key, out var values))
                return null;

            var value = values.FirstOrDefault();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }
}

/// <summary>
/// The board's filter predicate (#112) — pure, static, and the single place the AND-combination
/// lives, so <c>TaskFilterTests</c> can prove each clause is load-bearing without a browser.
/// </summary>
/// <remarks>
/// This is a HOST-PAGE concern applied at the <c>Items</c> call site, never a parameter on
/// <c>KanbanBoard</c>: that shell is generic over <c>&lt;TItem, TStatus&gt;</c> and shared with
/// /ideas, and it already documents the contract this relies on — "Items may be a
/// filtered/partial subset; the host resolves the anchor against
/// persisted order". Filtering therefore cannot corrupt a drag: <c>OnCardMoved</c>'s third argument
/// is the next RENDERED card's stable identity, and <c>MoveOnBoardAsync</c> resolves it against the
/// complete persisted column.
/// </remarks>
public static class TaskFilter
{
    /// <summary>Whether <paramref name="task"/> currently has any incomplete blocker dependency.</summary>
    public static bool HasIncompleteBlockers(TaskItem task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.WorkerBlocked
            || task.Dependencies.Any(d => d.DependsOnTaskItem is not null && d.DependsOnTaskItem.Status != WorkStatus.Done);
    }

    /// <summary>Whether a task survives every active clause of <paramref name="state"/> (AND).</summary>
    public static bool Matches(TaskItem task, TaskFilterState state) =>
        Matches(task, state, allowedFeatureIds: null);

    /// <summary>
    /// Whether a task survives every active clause of <paramref name="state"/> (AND), using
    /// <paramref name="allowedFeatureIds"/> when evaluating a selected feature subtree.
    /// </summary>
    public static bool Matches(TaskItem task, TaskFilterState state, IReadOnlySet<int>? allowedFeatureIds) =>
        Matches(task, state, allowedFeatureIds, alwaysVisibleTaskIds: null);

    /// <summary>
    /// Whether a task survives every active clause of <paramref name="state"/> (AND).
    /// Nested cards with active Fleet work stay visible even when subtasks are hidden.
    /// </summary>
    public static bool Matches(
        TaskItem task,
        TaskFilterState state,
        IReadOnlySet<int>? allowedFeatureIds,
        IReadOnlySet<int>? alwaysVisibleTaskIds,
        IReadOnlySet<int>? stuckTaskIds = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(state);

        var fleetVisible = alwaysVisibleTaskIds is not null && alwaysVisibleTaskIds.Contains(task.Id);
        var stuck = stuckTaskIds?.Contains(task.Id) == true;
        if (!state.ShowSubtasks && task.ParentTaskId.HasValue && !fleetVisible
            && !(state.Blocked == BlockedFilterMode.Blocked && (stuck || HasIncompleteBlockers(task))))
            return false;

        if (state.HideDone && task.Status == WorkStatus.Done)
            return false;

        if (state.Priorities.Count > 0 && !state.Priorities.Contains(task.Priority))
            return false;

        if (state.FeatureId is int selectedFeatureId)
        {
            if (allowedFeatureIds is not null)
            {
                if (!allowedFeatureIds.Contains(task.FeatureId))
                    return false;
            }
            else if (task.FeatureId != selectedFeatureId)
            {
                return false;
            }
        }

        if (state.Blocked != BlockedFilterMode.All)
        {
            var isBlocked = stuck || HasIncompleteBlockers(task);
            if (state.Blocked == BlockedFilterMode.Blocked && !isBlocked)
                return false;
            if (state.Blocked == BlockedFilterMode.Ready && isBlocked)
                return false;
        }

        if (!Contains(task.Assignee, state.Assignee))
            return false;

        if (!Contains(task.ClaimedBy, state.ClaimedBy))
            return false;

        if (!string.IsNullOrWhiteSpace(state.Search)
            && !Contains(task.Name, state.Search)
            && !Contains(task.Description, state.Search))
        {
            return false;
        }

        return true;
    }

    /// <summary>Narrow a task list with <see cref="Matches"/>, preserving the caller's order.</summary>
    public static List<TaskItem> Apply(IEnumerable<TaskItem> tasks, TaskFilterState state) =>
        Apply(tasks, state, allowedFeatureIds: null);

    /// <summary>Narrow a task list using a resolved feature subtree, preserving the caller's order.</summary>
    public static List<TaskItem> Apply(IEnumerable<TaskItem> tasks, TaskFilterState state, IReadOnlySet<int>? allowedFeatureIds) =>
        Apply(tasks, state, allowedFeatureIds, alwaysVisibleTaskIds: null);

    /// <summary>Narrow a task list, keeping nested cards with active Fleet work visible.</summary>
    public static List<TaskItem> Apply(
        IEnumerable<TaskItem> tasks,
        TaskFilterState state,
        IReadOnlySet<int>? allowedFeatureIds,
        IReadOnlySet<int>? alwaysVisibleTaskIds,
        IReadOnlySet<int>? stuckTaskIds = null)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return [.. tasks.Where(task => Matches(task, state, allowedFeatureIds, alwaysVisibleTaskIds, stuckTaskIds))];
    }

    /// <summary>Resolve <paramref name="rootFeatureId"/> and all descendant feature IDs in <paramref name="features"/>.</summary>
    public static HashSet<int> ResolveFeatureSubtree(IEnumerable<Feature> features, int rootFeatureId)
    {
        ArgumentNullException.ThrowIfNull(features);

        var children = features
            .Where(f => f.ParentFeatureId.HasValue)
            .GroupBy(f => f.ParentFeatureId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(c => c.Id).ToList());

        var result = new HashSet<int>();
        var queue = new Queue<int>();
        if (result.Add(rootFeatureId))
            queue.Enqueue(rootFeatureId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!children.TryGetValue(current, out var kids))
                continue;

            foreach (var kid in kids)
            {
                if (result.Add(kid))
                    queue.Enqueue(kid);
            }
        }

        return result;
    }

    /// <summary>Build indented hierarchical Area/Feature options ordered top-down by sort order and ID.</summary>
    public static List<FeatureFilterOption> BuildFeatureOptions(IEnumerable<Feature> features)
    {
        ArgumentNullException.ThrowIfNull(features);

        var list = features.OrderBy(f => f.SortOrder).ThenBy(f => f.Id).ToList();
        var byId = list.ToDictionary(f => f.Id);
        var children = list
            .Where(f => f.ParentFeatureId is int pid && pid != f.Id && byId.ContainsKey(pid))
            .GroupBy(f => f.ParentFeatureId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.SortOrder).ThenBy(c => c.Id).ToList());

        var roots = list
            .Where(f => f.ParentFeatureId is null || f.ParentFeatureId == f.Id || !byId.ContainsKey(f.ParentFeatureId.Value))
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Id);

        var options = new List<FeatureFilterOption>(list.Count);
        var visited = new HashSet<int>();

        void Visit(Feature feature, int depth)
        {
            if (!visited.Add(feature.Id))
                return;

            var label = depth == 0
                ? feature.Name
                : $"{new string('\u00A0', (depth - 1) * 2)}\u2514 {feature.Name}";
            options.Add(new FeatureFilterOption(feature.Id, label));

            if (children.TryGetValue(feature.Id, out var kids))
            {
                foreach (var child in kids)
                    Visit(child, depth + 1);
            }
        }

        foreach (var root in roots)
            Visit(root, 0);

        foreach (var remaining in list.Where(f => !visited.Contains(f.Id)))
            Visit(remaining, 0);

        return options;
    }

    /// <summary>
    /// Case-insensitive substring test where a blank NEEDLE passes (the clause is inactive) and a
    /// null/blank HAYSTACK fails an active clause (an unassigned task is not "assigned to bob").
    /// </summary>
    private static bool Contains(string? haystack, string? needle)
    {
        if (string.IsNullOrWhiteSpace(needle))
            return true;

        return !string.IsNullOrWhiteSpace(haystack)
            && haystack.Contains(needle.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
