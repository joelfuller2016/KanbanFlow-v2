using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>
/// Pure cycle-safe hierarchy helpers used by <c>ProjectOutline</c> to expose ancestor chains for
/// client-side hover highlighting across Steps, Tickets, and Phases.
/// </summary>
public static class OutlineHierarchy
{
    /// <summary>
    /// Maps each feature ID to its ordered inclusive ancestor chain
    /// <c>[featureId, parentFeatureId, grandparentFeatureId, ...]</c>, terminating safely if a
    /// parent reference is missing or cyclic.
    /// </summary>
    public static Dictionary<int, IReadOnlyList<int>> BuildFeatureAncestorMap(IEnumerable<Feature>? features) =>
        BuildAncestorChains(features, f => f.Id, f => f.ParentFeatureId, includeSelf: true);

    /// <summary>
    /// Maps each subtask ID to its strict ancestor subtask IDs
    /// <c>[parentSubtaskId, grandparentSubtaskId, ...]</c>, terminating safely on missing or cyclic
    /// references.
    /// </summary>
    public static Dictionary<int, IReadOnlyList<int>> BuildSubtaskAncestorMap(IEnumerable<Subtask>? subtasks) =>
        BuildAncestorChains(subtasks, s => s.Id, s => s.ParentSubtaskId, includeSelf: false);

    /// <summary>Formats ancestor IDs cleanly as comma-separated values for DOM attributes.</summary>
    public static string FormatCsv(IEnumerable<int> ids) => string.Join(',', ids);

    private static Dictionary<int, IReadOnlyList<int>> BuildAncestorChains<T>(
        IEnumerable<T>? items,
        Func<T, int> getId,
        Func<T, int?> getParentId,
        bool includeSelf)
        where T : class
    {
        var result = new Dictionary<int, IReadOnlyList<int>>();
        if (items is null)
            return result;

        var byId = new Dictionary<int, T>();
        foreach (var item in items)
        {
            byId[getId(item)] = item;
        }

        foreach (var (itemId, item) in byId)
        {
            var chain = new List<int>();
            var visited = new HashSet<int> { itemId };
            if (includeSelf)
            {
                chain.Add(itemId);
            }

            var current = item;
            while (getParentId(current) is int parentId
                && byId.TryGetValue(parentId, out var parent)
                && visited.Add(parentId))
            {
                chain.Add(parentId);
                current = parent;
            }

            result[itemId] = chain;
        }

        return result;
    }
}
