using KanbanFlow.Components.Shared;
using KanbanFlow.Models;

namespace KanbanFlow.Components.Pages;

public partial class ProjectView
{
    // Kept only for this project visit. Navigating never writes task/workflow records.
    private readonly List<OutlineItem> outlineHistory = [];
    private int outlineHistoryIndex = -1;
    private int outlineRevealRequest;
    private bool outlineFocusSelection;
    private bool outlineSortablesRefreshPending;
    private bool outlineRevealUnavailable;
    private bool outlineRevealFocusPending;
    private int outlineActionGeneration;

    private OutlineItem? CurrentOutlineItem => outlineHistoryIndex >= 0 &&
        OutlineItemExists(outlineHistory[outlineHistoryIndex]) ? outlineHistory[outlineHistoryIndex] : null;

    private bool OutlineItemExists(OutlineItem item) => item.Kind switch
    {
        OutlineItemKind.Feature => project?.Features.Any(f => f.Id == item.Id) == true,
        OutlineItemKind.Task => allTasks.Any(t => t.Id == item.Id),
        OutlineItemKind.Subtask => allTasks.Any(t => t.Subtasks.Any(s => s.Id == item.Id)),
        _ => false
    };

    private void SelectOutlineItem(OutlineItem item)
    {
        if (!OutlineItemExists(item)) return;
        outlineActionGeneration++;
        outlineRevealUnavailable = false;
        outlineRevealFocusPending = false;
        if (CurrentOutlineItem != item)
        {
            outlineHistory.RemoveRange(outlineHistoryIndex + 1, outlineHistory.Count - outlineHistoryIndex - 1);
            outlineHistory.Add(item);
            outlineHistoryIndex = outlineHistory.Count - 1;
        }
        RevealOutlineItem(item);
    }

    private int FindOutlineHistoryIndex(int direction)
    {
        for (var index = outlineHistoryIndex + direction; index >= 0 && index < outlineHistory.Count; index += direction)
        {
            if (OutlineItemExists(outlineHistory[index])) return index;
        }
        return -1;
    }

    private void NavigateOutline(int direction)
    {
        var index = FindOutlineHistoryIndex(direction);
        if (index < 0) return;
        outlineActionGeneration++;
        outlineHistoryIndex = index;
        // Keep keyboard focus on the header button so repeated navigation stays easy.
        RevealOutlineItem(outlineHistory[index]);
    }

    private void RevealOutlineItem(OutlineItem item, bool focus = false)
    {
        if (!OutlineItemExists(item)) return;
        var task = item.Kind switch
        {
            OutlineItemKind.Task => allTasks.First(t => t.Id == item.Id),
            OutlineItemKind.Subtask => allTasks.First(t => t.Subtasks.Any(s => s.Id == item.Id)),
            _ => null
        };
        if (item.Kind == OutlineItemKind.Subtask && task is not null) expandedTasks.Add(task.Id);
        if (task is not null)
        {
            var seenTasks = new HashSet<int> { task.Id };
            var parentTaskCursor = task.ParentTaskId;
            while (parentTaskCursor is int ptid && seenTasks.Add(ptid))
            {
                expandedTasks.Add(ptid);
                parentTaskCursor = allTasks.FirstOrDefault(t => t.Id == ptid)?.ParentTaskId;
            }
        }
        int? featureId = task?.FeatureId ?? item.Id;
        var visited = new HashSet<int>();
        while (featureId is int id && visited.Add(id))
        {
            var feature = project?.Features.FirstOrDefault(f => f.Id == id);
            if (feature is null) break;
            // Revealing a feature needs its ancestors, not its own children.
            if (item.Kind != OutlineItemKind.Feature || id != item.Id)
                outlineSortablesRefreshPending |= expandedFeatures.Add(id);
            featureId = feature.ParentFeatureId;
        }
        outlineFocusSelection = focus;
        outlineRevealRequest++;
    }

    private async Task ShowInOutline()
    {
        // The panel releases its focus trap before invoking this callback.
        var selection = CurrentOutlineItem;
        var projectId = Id;
        var actionGen = outlineActionGeneration;
        await OnDetailClose(returnFocus: false);
        if (_cts.IsCancellationRequested || Id != projectId || outlineActionGeneration != actionGen || detailPanelOpen) return;
        if (selection is not { } item || !OutlineItemExists(item))
        {
            outlineOpen = false;
            outlineRevealUnavailable = true;
            outlineRevealFocusPending = true;
            return;
        }
        if (CurrentOutlineItem != item) return;

        var mobile = await IsMobileDrawerAsync();
        if (_cts.IsCancellationRequested || Id != projectId || outlineActionGeneration != actionGen || detailPanelOpen || CurrentOutlineItem != item) return;
        outlineRevealUnavailable = false;
        pendingDetailFocusReturnTaskId = null;
        mobileHeaderMenuOpen = false;
        outlineOpen = mobile;
        if (!mobile)
        {
            sidebarStateTouchedByUser = true;
            outlineCollapsed = false;
            await PersistSidebarStateAsync();
            if (_cts.IsCancellationRequested || Id != projectId || outlineActionGeneration != actionGen || detailPanelOpen || outlineCollapsed || CurrentOutlineItem != item) return;
        }
        RevealOutlineItem(item, focus: true);
    }

    private void OpenOutlineTask(TaskItem task)
    {
        SelectOutlineItem(new(OutlineItemKind.Task, task.Id));
        OpenTaskDetail(task);
    }

    private void OpenOutlineSubtask(Subtask subtask)
    {
        var task = allTasks.FirstOrDefault(t => t.Id == subtask.TaskItemId);
        if (task is null) return;
        OpenTaskDetail(task, subtask.Id, forceTaskExpansion: true);
    }
}
