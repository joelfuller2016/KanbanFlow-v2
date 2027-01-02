using System.Text.Json;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace KanbanFlow.Components.Pages;

public partial class ProjectView
{
    private bool compactBoard, densityTouched, selectMode, bulkBusy;
    private bool boardPreview, previewTouched, doneCollapsed;
    private BoardFilters extraFilters = new();
    private Dictionary<int, string[]> labelsByTask = [];
    private string[] boardLabels = [];
    private Dictionary<int, string> bulkErrors = [];
    private readonly Queue<int> missingBriefs = new();
    private bool FiltersActive => filter.IsActive || extraFilters.Active;

    private async Task LoadBoardPreferencesAsync()
    {
        try
        {
            var preview = await JS.InvokeAsync<string?>("localStorage.getItem", _cts.Token, BoardScale.PreviewKey);
            if (!previewTouched && preview == "true")
            {
                ApplyBoardPreview(true);
                if (extraFilters.Fleet == BoardFleetState.Stuck) await RefreshStuckFilterAsync();
                StateHasChanged();
            }
            var saved = await JS.InvokeAsync<string?>("localStorage.getItem", _cts.Token, BoardScale.DensityKey);
            if (!densityTouched && saved == "compact")
            {
                compactBoard = true;
                StateHasChanged();
            }
        }
        catch (JSException) { }
        catch (OperationCanceledException) { }
    }

    private void ApplyBoardPreview(bool enabled)
    {
        boardPreview = doneCollapsed = enabled;
        selectMode = false;
        ResetCardSelection();
        extraFilters = enabled ? BoardFilters.FromUri(Nav.Uri) : new();
        if (extraFilters.Active) headerMenuOpen = true;
        ApplyFilter();
        outlineSortablesRefreshPending = true;
    }

    private async Task SetBoardPreviewAsync(bool enabled)
    {
        previewTouched = true;
        ApplyBoardPreview(enabled);
        if (extraFilters.Fleet == BoardFleetState.Stuck) await RefreshStuckFilterAsync();
        if (!enabled) _ = SyncFilterToUrlAsync();
        await SaveBoardPreferenceAsync(BoardScale.PreviewKey, enabled ? "true" : "false");
    }

    private Task SetDensityAsync(bool compact)
    {
        densityTouched = true;
        compactBoard = compact;
        return SaveBoardPreferenceAsync(BoardScale.DensityKey, compact ? "compact" : "comfortable");
    }

    private async Task SaveBoardPreferenceAsync(string key, string value)
    {
        try
        {
            await JS.InvokeVoidAsync("localStorage.setItem", _cts.Token, key, value);
        }
        catch (JSException) { } // Storage blocked. Keep the in-session choice.
        catch (OperationCanceledException) { }
    }

    private string? FleetKind(int id) => FleetStatusFor(id)?.Kind ?? fleetQueueByTask.GetValueOrDefault(id)?.Status;

    private async Task OnExtraFiltersChanged(BoardFilters next)
    {
        SetExtraFilters(next);
        if (next.Fleet == BoardFleetState.Stuck) await RefreshStuckFilterAsync();
    }

    private void SetExtraFilters(BoardFilters next)
    {
        extraFilters = next;
        UpdateFilter(filter);
    }

    private void RemoveText(TaskFilterState next)
    {
        filterTextResetToken++;
        UpdateFilter(next);
    }

    private IEnumerable<(string Text, Action Remove)> ActiveChips()
    {
        if (extraFilters.Fleet != BoardFleetState.All)
            yield return (BoardFilters.Display(extraFilters.Fleet), () => SetExtraFilters(extraFilters with { Fleet = BoardFleetState.All }));
        if (extraFilters.Label is string label)
            yield return ($"Label · {label}", () => SetExtraFilters(extraFilters with { Label = null }));
        if (!string.IsNullOrWhiteSpace(filter.Search))
            yield return ($"Search · {filter.Search}", () => RemoveText(filter with { Search = null }));
        if (!string.IsNullOrWhiteSpace(filter.Assignee))
            yield return ($"Assignee · {filter.Assignee}", () => RemoveText(filter with { Assignee = null }));
        if (!string.IsNullOrWhiteSpace(filter.ClaimedBy))
            yield return ($"Claimed by · {filter.ClaimedBy}", () => RemoveText(filter with { ClaimedBy = null }));
        if (filter.FeatureId is int id)
            yield return (featureFilterOptions.FirstOrDefault(f => f.Id == id)?.DisplayName ?? $"Feature #{id}", () => OnFeatureChanged(null));
        if (filter.Blocked != BlockedFilterMode.All)
            yield return (filter.Blocked.ToString(), () => UpdateFilter(filter with { Blocked = BlockedFilterMode.All }));
        foreach (var priority in filter.Priorities)
            yield return (priority.ToString(), () => OnPriorityToggled((priority, false)));
        if (filter.HideDone) yield return ("Hide done", () => OnHideDoneChanged(false));
        if (filter.ShowSubtasks) yield return ("Show subtasks", () => OnShowSubtasksChanged(false));
    }

    private void OnColumnCollapse((WorkStatus Status, bool Collapsed) change)
    {
        doneCollapsed = change.Collapsed;
        TrimSelection();
    }

    private void TrimSelection()
    {
        if (selectedCardIds.Count == 0 && lastSelectedCardId is null) return;
        var visible = filteredTasks.Where(t => !doneCollapsed || t.Status != WorkStatus.Done).Select(t => t.Id).ToHashSet();
        selectedCardIds.IntersectWith(visible);
        if (lastSelectedCardId is int id && !visible.Contains(id)) lastSelectedCardId = null;
    }

    private void ToggleSelectMode()
    {
        selectMode = !selectMode;
        ClearCardSelection();
    }

    private void ClearCardSelection()
    {
        if (targetingLane)
        {
            queueTargetMachine = queueTargetLane = "";
            targetingLane = false;
            Nav.NavigateTo($"/project/{Id}", replace: true);
        }
        ResetCardSelection();
    }

    private void ResetCardSelection()
    {
        selectedCardIds.Clear();
        lastSelectedCardId = null;
        bulkErrors.Clear();
        queueActionError = null;
        missingBriefs.Clear();
        briefPromptTaskIds = null;
        briefPromptTaskId = null;
        briefGoal = briefFiles = briefTest = briefDoneWhen = "";
    }

    private async Task ToggleCardSelection((TaskItem Task, bool ShiftKey) args)
    {
        if (!boardPreview) queueActionError = null;
        var order = args.ShiftKey && lastSelectedCardId.HasValue ? (boardPreview ? await GetColumnOrderAsync() : Array.Empty<string>()) : null;
        if (!filteredTasks.Any(t => t.Id == args.Task.Id) || (args.Task.Status == WorkStatus.Done && doneCollapsed)) return;
        BoardScale.Toggle(selectedCardIds, args.Task.Id, lastSelectedCardId, order is null ? null : VisibleBoardCardIds(order));
        lastSelectedCardId = args.Task.Id;
    }

    private async Task<string[]> GetColumnOrderAsync()
    {
        // Column drag changes CSS order, not the Razor enumeration.
        try
        {
            var key = "kf:board-layout:" + new Uri(Nav.Uri).AbsolutePath;
            var saved = await JS.InvokeAsync<string?>("localStorage.getItem", _cts.Token, key);
            if (saved is not null)
            {
                using var layout = JsonDocument.Parse(saved);
                if (layout.RootElement.ValueKind == JsonValueKind.Object && layout.RootElement.TryGetProperty("order", out var columns))
                    return columns.Deserialize<string[]>() ?? [];
            }
        }
        catch (JSException) { }
        catch (JsonException) { }
        catch (OperationCanceledException) { }
        return [];
    }

    private List<int> VisibleBoardCardIds(string[] order) =>
        Enum.GetValues<WorkStatus>().Where(s => !doneCollapsed || s != WorkStatus.Done)
            .OrderBy(s =>
            {
                var index = Array.IndexOf(order, s.ToString());
                return index < 0 ? int.MaxValue : index;
            })
            .SelectMany(s => OrderTasksInColumn(filteredTasks.Where(t => t.Status == s)))
            .Select(t => t.Id).ToList();

    private CancellationTokenSource? bulkCts;
    private CancellationToken BulkToken => (bulkCts ??= new()).Token;

    private void CancelBulk()
    {
        bulkCts?.Cancel();
        bulkCts?.Dispose();
        bulkCts = null;
        bulkBusy = false;
    }

    private Task MoveSelectedAsync(ChangeEventArgs e)
    {
        if (!Enum.TryParse<WorkStatus>(e.Value?.ToString(), out var status) || !Enum.IsDefined(status))
            return Task.CompletedTask;
        var projectId = Id;
        return RunCardsAsync(selectedCardIds, (id, ct) => TaskSvc.MoveOnBoardAsync(id, status, projectId, 0, "User", ct));
    }

    private Task PrioritizeSelectedAsync(ChangeEventArgs e)
    {
        if (!Enum.TryParse<TaskPriority>(e.Value?.ToString(), out var priority) || !Enum.IsDefined(priority))
            return Task.CompletedTask;
        return RunCardsAsync(selectedCardIds, (id, ct) => TaskSvc.UpdateAsync(id, new TaskUpdate(Priority: priority), "User", ct));
    }

    private bool AlreadyInFleet(int taskId) => fleetLiveLeaseTaskIds.Contains(taskId)
        || fleetQueueByTask.ContainsKey(taskId)
        || FleetStatusFor(taskId) is { } status && FleetCardStatusComposer.IsActiveBoardWork(status);

    private string? QueueSelectionReason => selectedCardIds.Any(AlreadyInFleet)
        ? "Deselect cards already in Fleet before sending this selection." : null;

    private Task QueueSelectedForFleetAsync() => QueueCardsForFleetAsync(selectedCardIds);

    private IReadOnlyList<int>? briefPromptTaskIds;

    private async Task QueueClassicAsync(IReadOnlyList<int> taskIds)
    {
        if (bulkBusy || project is null || project.Id != Id || taskIds.Count == 0) return;
        var projectId = Id;
        var ct = BulkToken;
        bulkBusy = true;
        try
        {
            foreach (var taskId in taskIds)
            {
                var bundle = await FleetPipeline.GetBriefBundleAsync(taskId, ct);
                ct.ThrowIfCancellationRequested();
                if (bundle.Brief is null)
                {
                    briefPromptTaskId = taskId;
                    briefPromptTaskIds = taskIds;
                    queueActionError = $"Card {taskId} needs a brief before it can be queued for build.";
                    return;
                }
            }
            await FleetQueue.AddWithoutReloadAsync(projectId, new(
                taskIds, null, "owner",
                new(string.IsNullOrWhiteSpace(queueTargetMachine) ? null : queueTargetMachine,
                    string.IsNullOrWhiteSpace(queueTargetEngine) ? null : queueTargetEngine,
                    string.IsNullOrWhiteSpace(queueTargetLane) ? null : queueTargetLane),
                null, null, null), ct);
            ct.ThrowIfCancellationRequested();
            ClearCardSelection();
            briefPromptTaskId = null;
            await LoadFleetQueueAsync();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            queueActionError = ex.Message;
            if (ex.Message.Contains("brief", StringComparison.OrdinalIgnoreCase) && taskIds.Count > 0)
            {
                briefPromptTaskId = taskIds[0];
                briefPromptTaskIds = taskIds;
            }
        }
        finally { if (!ct.IsCancellationRequested) bulkBusy = false; }
    }

    private Task QueueCardsForFleetAsync(IEnumerable<int> ids, bool resume = false)
    {
        var projectId = Id;
        if (ids.Any(AlreadyInFleet)) return Task.CompletedTask;
        if (!boardPreview) return QueueClassicAsync(ids.ToArray());
        var target = new FleetWorkQueueTarget(NullIfBlank(queueTargetMachine), NullIfBlank(queueTargetEngine), NullIfBlank(queueTargetLane));
        return RunCardsAsync(ids, async (id, ct) =>
        {
            var bundle = await FleetPipeline.GetBriefBundleAsync(id, ct);
            ct.ThrowIfCancellationRequested();
            if (bundle.Brief is null)
            {
                if (Id == projectId) missingBriefs.Enqueue(id);
                throw new InvalidOperationException("Brief required before queueing for build.");
            }
            await FleetQueue.AddWithoutReloadAsync(projectId, new([id], null, "owner", target, null, null, null), ct);
        }, resume);

        static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private async Task RunCardsAsync(IEnumerable<int> ids, Func<int, CancellationToken, Task> apply, bool resume = false)
    {
        if (bulkBusy || project is null || project.Id != Id || briefPromptTaskId.HasValue) return;
        var projectId = Id;
        var batch = ids.ToArray();
        var ct = BulkToken;
        bulkBusy = true;
        queueActionError = null;
        if (!resume) bulkErrors.Clear();
        try
        {
            var errors = await BoardScale.ApplyAsync(batch, id => apply(id, ct), ct);
            if (ct.IsCancellationRequested || Id != projectId) return;
            foreach (var id in batch)
            {
                if (errors.TryGetValue(id, out var message)) bulkErrors[id] = message;
                else
                {
                    selectedCardIds.Remove(id);
                    bulkErrors.Remove(id);
                }
            }
            if (missingBriefs.TryDequeue(out var next)) briefPromptTaskId = next;
            await LoadProject();
            await ReinitializeSortables();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { if (!ct.IsCancellationRequested) bulkBusy = false; }
    }

    private async Task SaveBriefPromptAsync()
    {
        if (bulkBusy || briefPromptTaskId is not int id) return;
        var ct = BulkToken;
        bulkBusy = true;
        try
        {
            await FleetPipeline.SaveBriefAsync(id, new(briefGoal, briefFiles, briefTest, briefDoneWhen, "owner"), ct);
            if (ct.IsCancellationRequested || briefPromptTaskId != id) return;
            briefGoal = briefFiles = briefTest = briefDoneWhen = "";
            briefPromptTaskId = null;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            queueActionError = $"#{id} · {ex.Message}";
            return;
        }
        finally { if (!ct.IsCancellationRequested) bulkBusy = false; }
        await QueueCardsForFleetAsync(briefPromptTaskIds ?? [id], resume: true);
    }
}
