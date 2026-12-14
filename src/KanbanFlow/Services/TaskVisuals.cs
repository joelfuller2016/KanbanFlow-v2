using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>
/// Pure visual presentation helpers shared by board cards, the project outline, task details,
/// and idea badges so priority colors and phase border colors stay consistent and unit-testable.
/// </summary>
public static class TaskVisuals
{
    /// <summary>Fallback left-border color when a task's feature cannot be resolved.</summary>
    public const string DefaultPhaseColor = "#64748b";

    /// <summary>
    /// Curated, high-contrast root-phase border palette. Intentionally omits danger red
    /// (<c>#dc3545</c>) so phase borders never visually masquerade as a Critical severity indicator.
    /// </summary>
    private static readonly string[] PhaseColors =
    [
        "#2563eb", // Indigo-Blue
        "#0d9488", // Teal
        "#7c3aed", // Violet
        "#d97706", // Amber
        "#059669", // Emerald
        "#db2777", // Magenta-Rose
        "#0284c7", // Sky Blue
        "#4f46e5"  // Deep Indigo
    ];

    /// <summary>
    /// Bootstrap background/ink utility classes for <see cref="TaskPriority"/>:
    /// ONLY Critical is red (<c>bg-danger</c>); High is yellow (<c>bg-warning text-dark</c>);
    /// Medium is blue (<c>bg-primary</c>); Low and unknown values are gray (<c>bg-secondary</c>).
    /// </summary>
    public static string PriorityColorClasses(TaskPriority priority) => priority switch
    {
        TaskPriority.Critical => "bg-danger",
        TaskPriority.High => "bg-warning text-dark",
        TaskPriority.Medium => "bg-primary",
        TaskPriority.Low => "bg-secondary",
        _ => "bg-secondary"
    };

    /// <summary>Full Bootstrap badge classes for a <see cref="TaskPriority"/> pill or badge.</summary>
    public static string PriorityBadgeClass(TaskPriority priority, bool pill = true) =>
        (pill ? "badge rounded-pill " : "badge ") + PriorityColorClasses(priority);

    /// <summary>Bootstrap text utility classes aligned with the unified severity palette.</summary>
    public static string PriorityTextClass(TaskPriority priority) => priority switch
    {
        TaskPriority.Critical => "text-danger fw-bold",
        TaskPriority.High => "text-warning",
        TaskPriority.Medium => "text-primary",
        TaskPriority.Low => "text-secondary",
        _ => "text-secondary"
    };

    /// <summary>
    /// Maps every feature ID in <paramref name="features"/> to a deterministic color determined by
    /// its root Phase (top-level feature ordered by <see cref="Feature.SortOrder"/> then
    /// <see cref="Feature.Id"/>). Descendant features inherit their root Phase color, and cycles
    /// terminate safely.
    /// </summary>
    public static Dictionary<int, string> BuildFeaturePhaseColors(IEnumerable<Feature>? features)
    {
        var result = new Dictionary<int, string>();
        if (features is null)
            return result;

        var byId = new Dictionary<int, Feature>();
        foreach (var feature in features)
        {
            byId[feature.Id] = feature;
        }

        if (byId.Count == 0)
            return result;

        var roots = byId.Values
            .Where(f => f.ParentFeatureId is null || !byId.ContainsKey(f.ParentFeatureId.Value))
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Id)
            .ToList();

        var rootColors = new Dictionary<int, string>(roots.Count);
        for (var i = 0; i < roots.Count; i++)
        {
            rootColors[roots[i].Id] = PhaseColors[i % PhaseColors.Length];
        }

        foreach (var feature in byId.Values)
        {
            if (result.ContainsKey(feature.Id))
                continue;

            var chain = new List<int>();
            var visited = new HashSet<int>();
            Feature? current = feature;
            string? resolved = null;

            while (current is not null && visited.Add(current.Id))
            {
                chain.Add(current.Id);
                if (rootColors.TryGetValue(current.Id, out var rootColor))
                {
                    resolved = rootColor;
                    break;
                }

                if (result.TryGetValue(current.Id, out var cachedColor))
                {
                    resolved = cachedColor;
                    break;
                }

                current = current.ParentFeatureId is int parentId && byId.TryGetValue(parentId, out var parent)
                    ? parent
                    : null;
            }

            if (resolved is null)
            {
                // Pure cycle with no external root: derive deterministically from lowest Id in cycle.
                var minId = chain.Min();
                resolved = PhaseColors[Math.Abs(minId) % PhaseColors.Length];
            }

            foreach (var id in chain)
            {
                result[id] = resolved;
            }
        }

        return result;
    }
}
