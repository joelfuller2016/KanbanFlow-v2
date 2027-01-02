using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace KanbanFlow.Components.Shared;

public enum BoardFleetState { All, NotInFleet, Queued, Working, NeedsYou, Stuck, Done }

public sealed record BoardFilters(BoardFleetState Fleet = BoardFleetState.All, string? Label = null)
{
    public bool Active => Fleet != BoardFleetState.All || Label is not null;

    public static string Display(BoardFleetState state) => state switch
    {
        BoardFleetState.All => "All fleet states",
        BoardFleetState.NotInFleet => "Not in fleet",
        BoardFleetState.Working => "Fleet working",
        BoardFleetState.NeedsYou => "Needs you",
        _ => state.ToString()
    };

    public string AppendTo(string query)
    {
        if (Fleet != BoardFleetState.All)
            query = QueryHelpers.AddQueryString(query, "fleetState", Fleet.ToString());
        return Label is null ? query : QueryHelpers.AddQueryString(query, "label", Label);
    }

    public static BoardFilters FromUri(string uri)
    {
        var query = QueryHelpers.ParseQuery(new Uri(uri).Query);
        var fleet = Enum.TryParse<BoardFleetState>(query.GetValueOrDefault("fleetState").ToString(), true, out var value)
            && Enum.IsDefined(value) ? value : BoardFleetState.All;
        return new(fleet, query.GetValueOrDefault("label").FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)));
    }

    // Both GitHub importers put labels in generated metadata. Ignore lookalikes in the body.
    public static string[] Labels(TaskItem task)
    {
        var header = MirroredDescription.SyncRecord(task.Description, "State");
        var separator = ',';
        if (header is null && task.Description?.StartsWith("**GitHub:** ", StringComparison.Ordinal) == true)
        {
            header = task.Description.Split('\n', 2)[0];
            separator = ';';
        }
        const string marker = " · **Labels:** ";
        var index = header?.IndexOf(marker, StringComparison.Ordinal) ?? -1;
        if (index < 0) return [];
        var labels = header![(index + marker.Length)..].Trim();
        return separator == ',' && labels == "none" ? [] :
            labels.Split(separator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    public bool Matches(TaskItem task, IReadOnlyList<string> labels, string? kind, bool active, bool needsApproval, bool stuck = false)
    {
        if (Label is not null && !labels.Contains(Label, StringComparer.OrdinalIgnoreCase)) return false;
        if (Fleet == BoardFleetState.All) return true;
        if (task.Status == WorkStatus.Done) return Fleet == BoardFleetState.Done;
        return Fleet switch
        {
            BoardFleetState.NotInFleet => !active && kind is null,
            BoardFleetState.Queued => kind == "queued",
            BoardFleetState.Working => !task.WorkerBlocked && (kind is "building" or "dispatched" or "review" or "qa"
                || (kind is null && active)),
            BoardFleetState.NeedsYou => needsApproval || task.WorkerBlocked || kind == "deploy",
            BoardFleetState.Stuck => stuck || TaskFilter.HasIncompleteBlockers(task),
            _ => false
        };
    }
}

public static class BoardScale
{
    public const string PreviewKey = "kanbanflow.boardPreview.v1";
    public const string DensityKey = "kanbanflow.boardDensity.v1";

    public static void Toggle(HashSet<int> selected, int id, int? anchor, List<int>? visibleRange)
    {
        if (visibleRange is not null && anchor.HasValue)
        {
            var start = visibleRange.IndexOf(anchor.Value);
            var end = visibleRange.IndexOf(id);
            if (start >= 0 && end >= 0)
            {
                for (var i = Math.Min(start, end); i <= Math.Max(start, end); i++)
                    selected.Add(visibleRange[i]);
                return;
            }
        }
        if (!selected.Add(id)) selected.Remove(id);
    }

    public static async Task<Dictionary<int, string>> ApplyAsync(IEnumerable<int> ids,
        Func<int, Task> apply, CancellationToken token)
    {
        var failures = new Dictionary<int, string>();
        foreach (var id in ids.Distinct().ToArray())
        {
            token.ThrowIfCancellationRequested();
            try { await apply(id); }
            catch (Exception ex) when (!token.IsCancellationRequested) { failures[id] = ex.Message; }
        }
        return failures;
    }
}
