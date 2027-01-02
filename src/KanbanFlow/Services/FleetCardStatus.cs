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
    bool OnTile)
{
    internal FleetStageState? Work { get; init; }
}

public static class FleetCardStatusComposer
{
    public static FleetCardStatusView? Map(TaskItem task, FleetWorkQueueItemView? queue,
        FleetTaskLeaseView? lease, string? heartbeatLane, string? pipeline = null, string? phase = null)
    {
        var queued = queue?.Status == FleetWorkQueueStatuses.Queued;
        var dispatched = queue?.Status == FleetWorkQueueStatuses.Dispatched;
        var lane = lease?.LaneId;
        if (task.Status == WorkStatus.Done || pipeline == "done")
            return new(task.Id, "Done", "done", queue?.Position, lane, true);

        var work = FleetStageState.Resolve(pipeline, queued || dispatched ? queue?.Stage : null,
            queue?.Status, lane, lease?.MachineId, phase);
        if (work == null && heartbeatLane != null && !queued && !dispatched)
            return new(task.Id, $"Building · {heartbeatLane}", "building", queue?.Position, null, true);
        if (work == null) return null;
        var (kind, label) = work.Stage switch
        {
            "build" when queued && lease == null => ("queued", $"Queued #{queue!.Position}"),
            "build" when lease != null => ("building", $"Building · {lane}"),
            "build" when dispatched => ("dispatched", $"Dispatched · {queue?.DispatchedLaneId ?? "bot"}"),
            "build" => ("building", "Build"),
            "deploy" => ("deploy", "Awaiting deploy"),
            _ => (work.Stage, work.Name)
        };
        return new(task.Id, label, kind, queue?.Position, lane, kind != "queued") { Work = work };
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
    TimeProvider clock, GitHubReadCache? github = null)
{
    public async Task<IReadOnlyDictionary<int, FleetCardStatusView>> ListAsync(
        int projectId, CancellationToken ct = default) =>
        await ListForPipelineAsync(projectId, await queue.ListPipelineAsync(projectId, ct), ct);

    internal async Task<IReadOnlyDictionary<int, FleetCardStatusView>> ListForPipelineAsync(
        int projectId, IReadOnlyList<FleetWorkQueueItemView> pipeline, CancellationToken ct = default,
        IReadOnlyList<FleetTaskLeaseView>? activeLeases = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var taskRows = await db.Tasks.AsNoTracking()
            .Where(t => t.Feature.ProjectId == projectId)
            .Select(t => new
            {
                t.Id, t.Status,
                Pipeline = db.FleetCardPipelines.Where(p => p.TaskId == t.Id).Select(p => p.Stage).FirstOrDefault(),
                LastQueue = db.FleetWorkQueueItems.Where(q => q.TaskId == t.Id)
                    .OrderByDescending(q => q.Id).Select(q => q.Status).FirstOrDefault()
            })
            .ToListAsync(ct);
        var queueByTask = pipeline
            .GroupBy(i => i.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => FleetWorkQueueStatuses.IsActive(i.Status))
                .ThenByDescending(i => i.Id).First());
        var leaseByTask = (activeLeases ?? await leases.ListActiveAsync(ct))
            .Where(l => l.ProjectId == projectId)
            .GroupBy(l => l.TaskId)
            .ToDictionary(g => g.Key, g => g.First());
        var now = clock.GetUtcNow();
        var heartbeatByCard = (await heartbeats.ListAsync(ct))
            .Where(h => h.CardId is int && heartbeats.IsFresh(h, now))
            .GroupBy(h => h.CardId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.ReceivedAt).First());

        var leaseIds = leaseByTask.Values.Select(l => l.Id).ToArray();
        var phases = await db.FleetTaskLeases.AsNoTracking().Where(l => leaseIds.Contains(l.Id))
            .Select(l => new
            {
                l.Id,
                Phase = db.FleetPhaseEvents.Where(e => e.TaskId == l.TaskId && e.LeaseId == l.Id && e.OccurredAt >= l.AcquiredAt)
                    .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).Select(e => e.Phase).FirstOrDefault()
            }).ToDictionaryAsync(l => l.Id, l => l.Phase, ct);

        var decisions = await FleetDecision.ReadAsync(db, github, ct, projectId: projectId, utcNow: now.UtcDateTime, heartbeats: heartbeats);
        var result = new Dictionary<int, FleetCardStatusView>();
        foreach (var row in taskRows)
        {
            var task = new TaskItem { Id = row.Id, Name = "", Status = row.Status };
            queueByTask.TryGetValue(task.Id, out var item);
            leaseByTask.TryGetValue(task.Id, out var lease);
            heartbeatByCard.TryGetValue(task.Id, out var beat);
            var lane = beat is null
                ? null
                : (!string.IsNullOrWhiteSpace(beat.WorktreeBranch) ? beat.WorktreeBranch : beat.MachineName);
            // Removing a queue item leaves its pipeline row behind.
            var pipelineStage = row.LastQueue == FleetWorkQueueStatuses.Removed && lease == null ? null : row.Pipeline;
            var status = FleetCardStatusComposer.Map(task, item, lease, lane, pipelineStage,
                lease == null ? null : phases.GetValueOrDefault(lease.Id));
            if (status?.Work is { } work && decisions.TryGetValue(task.Id, out var decision))
                status = status with { Work = work with { Decision = decision }, Label = decision.Stage == "build" ? status.Label : decision.StageLabel };
            if (status is not null)
                result[task.Id] = status;
        }

        return result;
    }
}
