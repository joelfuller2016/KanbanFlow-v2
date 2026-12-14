using System.Text.Json;
using KanbanFlow.Models;
using KanbanFlow.Services.Exports;

namespace KanbanFlow.Services;

/// <summary>
/// Builds compact plain-English preview excerpts and ordered step payloads for hover tooltips in
/// the project Outline, reusing <see cref="MirroredDescription"/> sync-header stripping and
/// <see cref="ReportDescriptionParser"/> markdown-to-plain-text normalization.
/// </summary>
public static class OutlinePreviewFormatter
{
    public const int DefaultMaxLength = 210;

    private static readonly JsonSerializerOptions StepJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>Serialized compact representation of a step displayed inside the hover popup.</summary>
    public sealed record PreviewStepItem(int Id, string Text, bool Done, int Depth);

    public static string BuildExcerpt(string? description, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrWhiteSpace(description) || maxLength <= 0)
            return string.Empty;

        var scanLimit = MirroredDescription.ScanChars;
        var bounded = description.Length > scanLimit
            ? description[..(char.IsHighSurrogate(description[scanLimit - 1]) ? scanLimit - 1 : scanLimit)]
            : description;

        var trimmedStart = bounded.TrimStart();
        if (trimmedStart.StartsWith("<!--", StringComparison.Ordinal)
            && trimmedStart.Contains("kanbanflow-sync", StringComparison.Ordinal))
        {
            // Delegate unclosed/edge mirror blocks to MirroredDescription's guarded Excerpt first.
            var syncBlock = MirroredDescription.SyncBlock(bounded);
            if (syncBlock is null)
                return string.Empty;

            var afterMirror = bounded[syncBlock.Length..].TrimStart();
            if (string.IsNullOrWhiteSpace(afterMirror))
                return string.Empty;

            var parsedMirrored = ReportDescriptionParser.Split(afterMirror);
            return ReportDescriptionParser.ToPlainText(parsedMirrored.OverviewMarkdown ?? afterMirror, maxLength);
        }

        var parsed = ReportDescriptionParser.Split(bounded);
        var source = parsed.OverviewMarkdown ?? bounded;
        return ReportDescriptionParser.ToPlainText(source, maxLength);
    }

    /// <summary>Normalizes subtask step text to clean, compact plain text for preview popups.</summary>
    public static string CleanStepText(string? text, int maxLength = 180) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : ReportDescriptionParser.ToPlainText(text, maxLength);

    /// <summary>
    /// Builds a bounded, cycle-safe camelCase JSON array of steps ordered top-down (`SortOrder`,
    /// `Id`) so the hover popup displays all steps of a ticket and highlights the hovered step.
    /// </summary>
    public static string BuildStepsJson(IEnumerable<Subtask>? subtasks, int maxItems = 20, int maxTextLength = 160)
    {
        if (subtasks is null || maxItems <= 0)
            return string.Empty;

        var ordered = subtasks
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Id)
            .ToList();

        if (ordered.Count == 0)
            return string.Empty;

        var byId = new Dictionary<int, Subtask>(ordered.Count);
        foreach (var subtask in ordered)
        {
            byId.TryAdd(subtask.Id, subtask);
        }

        var childrenByParent = new Dictionary<int, List<Subtask>>();
        var roots = new List<Subtask>();

        foreach (var subtask in ordered)
        {
            if (subtask.ParentSubtaskId is int parentId && parentId != subtask.Id && byId.ContainsKey(parentId))
            {
                if (!childrenByParent.TryGetValue(parentId, out var list))
                {
                    list = [];
                    childrenByParent[parentId] = list;
                }
                list.Add(subtask);
            }
            else
            {
                roots.Add(subtask);
            }
        }

        var items = new List<PreviewStepItem>(Math.Min(ordered.Count, maxItems));
        var visited = new HashSet<int>();

        void Visit(Subtask current, int depth)
        {
            if (items.Count >= maxItems || !visited.Add(current.Id))
                return;

            items.Add(new PreviewStepItem(
                current.Id,
                CleanStepText(current.Text, maxTextLength),
                current.Completed,
                depth));

            if (!childrenByParent.TryGetValue(current.Id, out var children))
                return;

            foreach (var child in children)
            {
                if (items.Count >= maxItems)
                    break;
                Visit(child, depth + 1);
            }
        }

        foreach (var root in roots)
        {
            if (items.Count >= maxItems)
                break;
            Visit(root, 0);
        }

        // Fallback pass ensures pure cycles with no root still surface cleanly.
        if (items.Count < maxItems)
        {
            foreach (var subtask in ordered)
            {
                if (items.Count >= maxItems)
                    break;
                if (!visited.Contains(subtask.Id))
                    Visit(subtask, 0);
            }
        }

        return items.Count == 0 ? string.Empty : JsonSerializer.Serialize(items, StepJsonOptions);
    }

    /// <summary>
    /// Builds a bounded, cycle-safe camelCase JSON array of steps combining recursive child
    /// <see cref="TaskItem"/>s and any legacy <see cref="Subtask"/>s under <paramref name="rootTask"/>.
    /// </summary>
    public static string BuildStepsJson(
        IEnumerable<TaskItem>? allProjectTasks,
        TaskItem? rootTask,
        int maxItems = 20,
        int maxTextLength = 160)
    {
        if (rootTask is null || maxItems <= 0)
            return string.Empty;

        var items = new List<PreviewStepItem>(maxItems);

        if (allProjectTasks is not null)
        {
            var tasks = allProjectTasks.ToList();
            var byId = new Dictionary<int, TaskItem>(tasks.Count);
            foreach (var t in tasks)
                byId.TryAdd(t.Id, t);

            var childrenByParent = new Dictionary<int, List<TaskItem>>();
            foreach (var t in tasks)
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
                list.Sort((a, b) => TaskOrdering.Compare(a.SortOrder, a.Id, b));

            var visitedTasks = new HashSet<int> { rootTask.Id };

            void VisitTask(TaskItem current, int depth)
            {
                if (items.Count >= maxItems)
                    return;

                items.Add(new PreviewStepItem(
                    current.Id,
                    CleanStepText(current.Name, maxTextLength),
                    current.Status == WorkStatus.Done,
                    depth));

                if (!childrenByParent.TryGetValue(current.Id, out var children))
                    return;

                foreach (var child in children)
                {
                    if (items.Count >= maxItems)
                        break;
                    if (visitedTasks.Add(child.Id))
                        VisitTask(child, depth + 1);
                }
            }

            if (childrenByParent.TryGetValue(rootTask.Id, out var directChildren))
            {
                foreach (var child in directChildren)
                {
                    if (items.Count >= maxItems)
                        break;
                    if (visitedTasks.Add(child.Id))
                        VisitTask(child, 0);
                }
            }
        }

        if (items.Count < maxItems && rootTask.Subtasks is { Count: > 0 })
        {
            var legacyRaw = BuildStepsJson(rootTask.Subtasks, maxItems - items.Count, maxTextLength);
            if (!string.IsNullOrEmpty(legacyRaw))
            {
                var legacyItems = JsonSerializer.Deserialize<List<PreviewStepItem>>(legacyRaw, StepJsonOptions);
                if (legacyItems is not null)
                    items.AddRange(legacyItems);
            }
        }

        return items.Count == 0 ? string.Empty : JsonSerializer.Serialize(items, StepJsonOptions);
    }
}
