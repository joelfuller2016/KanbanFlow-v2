using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetCardStatusView(
    int TaskId,
    string Label,
    string Kind,
    int? QueuePosition,
    string? LaneId,
    bool OnTile);

public static class FleetCardStatusComposer
{
    public static FleetCardStatusView? Map(
        TaskItem task,
        FleetWorkQueueItemView? queue,
        FleetTaskLeaseView? lease,
        string? heartbeatLane)
    {
        var queued = string.Equals(queue?.Status, FleetWorkQueueStatuses.Queued, StringComparison.OrdinalIgnoreCase);
        var dispatched = string.Equals(queue?.Status, FleetWorkQueueStatuses.Dispatched, StringComparison.OrdinalIgnoreCase);
        var doneQueue = string.Equals(queue?.Status, FleetWorkQueueStatuses.Done, StringComparison.OrdinalIgnoreCase);
        var stage = string.IsNullOrWhiteSpace(queue?.Stage) ? FleetWorkQueueStages.Build : queue!.Stage;
        var lane = lease?.LaneId ?? queue?.DispatchedLaneId ?? heartbeatLane;

        if (task.Status == WorkStatus.Done)
            return new(task.Id, "Done", "done", queue?.Position, lane, true);

        if (queued && string.Equals(stage, FleetWorkQueueStages.Build, StringComparison.OrdinalIgnoreCase))
            return new(task.Id, $"Queued #{queue!.Position}", "queued", queue.Position, null, false);

        if (lease is not null || !string.IsNullOrWhiteSpace(heartbeatLane))
        {
            var bot = string.IsNullOrWhiteSpace(lane) ? "bot" : lane;
            if (string.Equals(stage, FleetWorkQueueStages.Qa, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "QA", "qa", queue?.Position, lane, true);
            if (string.Equals(stage, FleetWorkQueueStages.Deploy, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "Awaiting deploy", "deploy", queue?.Position, lane, true);
            if (task.Status == WorkStatus.Review || string.Equals(stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "Review", "review", queue?.Position, lane, true);
            return new(task.Id, $"Building · {bot}", "building", queue?.Position, lane, true);
        }

        if (dispatched)
        {
            var bot = string.IsNullOrWhiteSpace(lane) ? "bot" : lane;
            if (string.Equals(stage, FleetWorkQueueStages.Qa, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "QA", "qa", queue?.Position, lane, true);
            if (string.Equals(stage, FleetWorkQueueStages.Deploy, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "Awaiting deploy", "deploy", queue?.Position, lane, true);
            if (task.Status == WorkStatus.Review || string.Equals(stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "Review", "review", queue?.Position, lane, true);
            return new(task.Id, $"Dispatched · {bot}", "dispatched", queue?.Position, lane, true);
        }

        if (queued)
        {
            if (string.Equals(stage, FleetWorkQueueStages.Qa, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "QA", "qa", queue?.Position, null, true);
            if (string.Equals(stage, FleetWorkQueueStages.Deploy, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "Awaiting deploy", "deploy", queue?.Position, null, true);
            if (string.Equals(stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "Review", "review", queue?.Position, null, true);
        }

        if (task.Status == WorkStatus.Done && doneQueue)
            return new(task.Id, "Done", "done", queue?.Position, lane, true);

        if (doneQueue || queue is not null)
        {
            if (string.Equals(stage, FleetWorkQueueStages.Qa, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "QA", "qa", queue?.Position, lane, true);
            if (string.Equals(stage, FleetWorkQueueStages.Deploy, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "Awaiting deploy", "deploy", queue?.Position, lane, true);
            if (task.Status == WorkStatus.Review || string.Equals(stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase))
                return new(task.Id, "Review", "review", queue?.Position, lane, true);
        }

        return null;
    }

    /// <summary>
    /// Nested board cards stay visible with Subtasks off only while Fleet work is active:
    /// Queued, Building, Review, QA, Deploy, or a live lease on a card that is not Done.
    /// </summary>
    public static bool IsActiveBoardWork(FleetCardStatusView status) => status.Kind switch
    {
        "queued" or "building" or "dispatched" or "review" or "qa" or "deploy" => true,
        "done" => false,
        _ => false
    };

    public static HashSet<int> ActiveBoardTaskIds(
        IEnumerable<FleetWorkQueueItemView> queueItems,
        IEnumerable<FleetCardStatusView> statuses,
        IEnumerable<int> liveLeaseTaskIds,
        IReadOnlyDictionary<int, WorkStatus> taskStatusById)
    {
        ArgumentNullException.ThrowIfNull(queueItems);
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(liveLeaseTaskIds);
        ArgumentNullException.ThrowIfNull(taskStatusById);

        var ids = new HashSet<int>();
        foreach (var item in queueItems)
        {
            if (FleetWorkQueueStatuses.IsActive(item.Status) && IsOpenBoardTask(item.TaskId, taskStatusById))
                ids.Add(item.TaskId);
        }

        foreach (var status in statuses)
        {
            if (IsActiveBoardWork(status) && IsOpenBoardTask(status.TaskId, taskStatusById))
                ids.Add(status.TaskId);
        }

        foreach (var taskId in liveLeaseTaskIds)
        {
            if (IsOpenBoardTask(taskId, taskStatusById))
                ids.Add(taskId);
        }

        return ids;
    }

    private static bool IsOpenBoardTask(int taskId, IReadOnlyDictionary<int, WorkStatus> taskStatusById) =>
        taskStatusById.TryGetValue(taskId, out var status) && status != WorkStatus.Done;
}

public sealed class FleetCardStatusService(
    IDbContextFactory<AppDbContext> factory,
    FleetWorkQueueStore queue,
    FleetLeaseStore leases,
    FleetHeartbeatStore heartbeats,
    TimeProvider clock)
{
    public async Task<IReadOnlyDictionary<int, FleetCardStatusView>> ListAsync(
        int projectId, CancellationToken ct = default) =>
        await ListForPipelineAsync(projectId, await queue.ListPipelineAsync(projectId, ct), ct);

    internal async Task<IReadOnlyDictionary<int, FleetCardStatusView>> ListForPipelineAsync(
        int projectId, IReadOnlyList<FleetWorkQueueItemView> pipeline, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var taskRows = await db.Tasks.AsNoTracking()
            .Where(t => t.Feature.ProjectId == projectId)
            .Select(t => new { t.Id, t.Status })
            .ToListAsync(ct);
        var tasks = taskRows.Select(t => new TaskItem { Id = t.Id, Name = "", Status = t.Status }).ToList();
        var queueByTask = pipeline
            .GroupBy(i => i.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.QueuedAt).First());
        var leaseByTask = (await leases.ListActiveAsync(ct))
            .Where(l => l.ProjectId == projectId)
            .GroupBy(l => l.TaskId)
            .ToDictionary(g => g.Key, g => g.First());
        var now = clock.GetUtcNow();
        var heartbeatByCard = (await heartbeats.ListAsync(ct))
            .Where(h => h.CardId is int && heartbeats.IsFresh(h, now))
            .GroupBy(h => h.CardId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.ReceivedAt).First());

        var result = new Dictionary<int, FleetCardStatusView>();
        foreach (var task in tasks)
        {
            queueByTask.TryGetValue(task.Id, out var item);
            leaseByTask.TryGetValue(task.Id, out var lease);
            heartbeatByCard.TryGetValue(task.Id, out var beat);
            var lane = beat is null
                ? null
                : (!string.IsNullOrWhiteSpace(beat.WorktreeBranch) ? beat.WorktreeBranch : beat.MachineName);
            var status = FleetCardStatusComposer.Map(task, item, lease, lane);
            if (status is not null)
                result[task.Id] = status;
        }

        return result;
    }
}
