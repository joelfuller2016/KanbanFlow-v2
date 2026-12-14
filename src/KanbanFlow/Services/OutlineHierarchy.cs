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

    /// <summary>True when at least one project phase/feature is expanded in the outline.</summary>
    public static bool ArePhasesExpanded(Project? project, IReadOnlySet<int> expandedFeatures) =>
        project is not null && project.Features.Any(f => expandedFeatures.Contains(f.Id));

    /// <summary>True when at least one phase and one task with subtasks are both expanded.</summary>
    public static bool AreStepsExpanded(
        Project? project,
        IReadOnlySet<int> expandedFeatures,
        IReadOnlySet<int> expandedTasks) =>
        ArePhasesExpanded(project, expandedFeatures)
        && project!.Features.SelectMany(f => f.Tasks).Any(t => t.Subtasks.Count > 0 && expandedTasks.Contains(t.Id));

    /// <summary>
    /// Collapses all phases and steps when any phase is expanded; otherwise expands all phases so
    /// tasks are visible. Returns true when previously closed features were expanded.
    /// </summary>
    public static bool ToggleAllPhases(Project? project, HashSet<int> expandedFeatures, HashSet<int> expandedTasks)
    {
        if (project is null || project.Features.Count == 0)
            return false;

        if (ArePhasesExpanded(project, expandedFeatures))
        {
            expandedFeatures.Clear();
            expandedTasks.Clear();
            return false;
        }

        return ExpandAllFeatures(project, expandedFeatures);
    }

    /// <summary>
    /// Focuses the outline on Phases + Tasks (collapsing steps or expanding closed phases), or
    /// collapses down to Phases only when already showing Phases + Tasks without steps. Returns true
    /// when previously closed features were expanded.
    /// </summary>
    public static bool ToggleAllTasks(Project? project, HashSet<int> expandedFeatures, HashSet<int> expandedTasks)
    {
        if (project is null || project.Features.Count == 0)
            return false;

        var phasesOpen = ArePhasesExpanded(project, expandedFeatures);
        var stepsOpen = AreStepsExpanded(project, expandedFeatures, expandedTasks);
        if (!phasesOpen || stepsOpen)
        {
            expandedTasks.Clear();
            return ExpandAllFeatures(project, expandedFeatures);
        }

        expandedFeatures.Clear();
        expandedTasks.Clear();
        return false;
    }

    /// <summary>
    /// Collapses all subtask steps while keeping phases/tasks open, or expands all phases and all
    /// tasks containing steps. Returns true when previously closed features were expanded.
    /// </summary>
    public static bool ToggleAllSteps(Project? project, HashSet<int> expandedFeatures, HashSet<int> expandedTasks)
    {
        if (project is null || project.Features.Count == 0)
            return false;

        if (AreStepsExpanded(project, expandedFeatures, expandedTasks))
        {
            expandedTasks.Clear();
            return false;
        }

        var expandedAnyFeature = ExpandAllFeatures(project, expandedFeatures);
        foreach (var task in project.Features.SelectMany(f => f.Tasks))
        {
            if (task.Subtasks.Count > 0)
            {
                expandedTasks.Add(task.Id);
            }
        }

        return expandedAnyFeature;
    }

    private static bool ExpandAllFeatures(Project project, HashSet<int> expandedFeatures)
    {
        var expandedAny = false;
        foreach (var feature in project.Features)
        {
            if (expandedFeatures.Add(feature.Id))
            {
                expandedAny = true;
            }
        }

        return expandedAny;
    }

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
