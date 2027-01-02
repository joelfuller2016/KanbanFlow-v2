using System.Security.Cryptography;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record WorkerCommand(string Version, string? MachineId = null, string? LaneId = null,
    int? UndoEventId = null, bool OwnerApproved = false);
public sealed record WorkerResult(string Message, bool Stale = false, int? UndoEventId = null,
    DateTime? UndoUntil = null, string? Log = null);
public sealed record WorkerLane(string MachineId, string Name, bool Busy, string? Role)
{
    internal string EffectiveRole => string.IsNullOrWhiteSpace(Role) ? FleetWorkQueueRoles.Dev : Role;

    internal string? DisabledReason(string requiredRole) =>
        EffectiveRole.Equals(requiredRole, StringComparison.OrdinalIgnoreCase)
            ? null : $"This stage requires the {requiredRole} role. This lane runs {EffectiveRole}.";
}

public sealed class WorkerActionService(IDbContextFactory<AppDbContext> factory, TimeProvider clock,
    FleetWorkQueueStore queue, FleetHandoffPipelineService pipeline, FleetPhaseEventStore phases,
    FleetHeartbeatStore beats, FleetAssignmentStore assignments, ClaimTtlSetting ttl, GitHubReadCache? github = null)
{
    private const string Owner = "owner";
    private sealed record UndoData(int ItemId, int Index, string Version);
    private sealed record Snapshot(WorkerControls Controls, TaskItem Card, FleetCardPipeline? Pipeline,
        FleetWorkQueueItem? Item, List<FleetWorkQueueItem> Order, FleetCardBrief? Brief, string Stage, bool Ready);

    public async Task<WorkerLane[]> LanesAsync(int projectId, CancellationToken ct = default)
    {
        var machines = await assignments.ListAsync(projectId, ct: ct);
        var now = clock.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(ct);
        var leases = await db.FleetTaskLeases.Where(l => l.ExpiresAt > now.UtcDateTime)
            .Select(l => new { l.MachineId, l.LaneId }).ToListAsync(ct);
        return machines.Where(m => m.Enabled && m.MaxLanes > 0)
            .SelectMany(m => beats.WorkerLanes(m.MachineId, now).Where(l => !l.Stale && l.State != "offline")
                .Select(l => new WorkerLane(m.MachineId, l.Name, l.State != "idle" ||
                    leases.Any(x => x.MachineId == m.MachineId && x.LaneId == l.Name), l.Role))).ToArray();
    }

    public async Task<WorkerControls> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return (await ReadAsync(db, id, ct)).Controls;
    }

    private async Task<Snapshot> ReadAsync(AppDbContext db, int id, CancellationToken ct)
    {
        var task = await db.Tasks.Include(t => t.Feature).SingleOrDefaultAsync(t => t.Id == id, ct)
            ?? throw new TaskNotFoundException(id);
        var project = task.Feature.ProjectId;
        var row = await db.FleetCardPipelines.SingleOrDefaultAsync(p => p.TaskId == id, ct);
        var item = await db.FleetWorkQueueItems.Where(i => i.TaskId == id)
            .OrderByDescending(i => i.Status == "queued" || i.Status == "dispatched")
            .ThenByDescending(i => i.Id).FirstOrDefaultAsync(ct);
        List<FleetWorkQueueItem> order = item?.Status is not ("queued" or "removed") ? [] :
            await db.FleetWorkQueueItems.Where(i => i.ProjectId == project && i.Status == "queued")
                .OrderBy(i => i.Position).ThenBy(i => i.Id).ToListAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var lease = await db.FleetTaskLeases.SingleOrDefaultAsync(l => l.TaskId == id && l.ExpiresAt > now, ct);
        var lane = lease == null ? null : (await phases.ActiveAsync(lease.MachineId, lease.LaneId, ct))
            .FirstOrDefault(l => l.LeaseId == lease.Id);
        var done = task.Status == WorkStatus.Done;
        var work = FleetStageState.Resolve(done ? "done" : row?.Stage,
            FleetWorkQueueStatuses.IsActive(item?.Status) ? item!.Stage : null, done ? "done" : item?.Status,
            lease?.LaneId, lease?.MachineId, lane?.Phase);
        if (work != null && (row != null || item?.Status == "queued"))
            work = work with { Decision = (await FleetDecision.ReadAsync(db, github, ct, id, utcNow: now, heartbeats: beats)).GetValueOrDefault(id) };
        var holder = ClaimPolicy.IsStale(task.ClaimedBy, task.ClaimedAt, now, ttl.Value) ? null : task.ClaimedBy;
        var state = WorkerActionRegistry.State(work, task.WorkerBlocked, lane, holder);
        var stage = work?.Stage ?? row?.Stage ?? item?.Stage ?? "build";
        var requiredRole = item?.Stage == stage ? item.Role : FleetPipelineStages.RoleFor(stage);
        var brief = await db.FleetCardBriefs.SingleOrDefaultAsync(b => b.TaskId == id, ct);
        var ready = stage != "build" || brief != null && !new[] { brief.Goal, brief.FilesToTouch, brief.TestPlan, brief.DoneWhen }
            .Any(string.IsNullOrWhiteSpace);
        var pr = work?.Decision?.PrUrl ?? (done ? row?.GitHubPrUrl : null);
        if (!Uri.TryCreate(pr, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) pr = null;
        var commit = await db.FleetCardEvents.Where(e => e.TaskId == id && e.Kind == FleetCardEventKinds.Commit)
            .MaxAsync(e => (DateTime?)e.CreatedAt, ct);
        // Use the deployment receipt for this merge, falling back to PROD as in docs/fleet-api.md.
        var environment = row?.MergeSha == null ? "PROD" : await db.FleetDeployments
            .Where(d => d.TaskId == id && d.Sha == row.MergeSha)
            .OrderByDescending(d => d.Id).Select(d => d.Environment).FirstOrDefaultAsync(ct) ?? "PROD";
        var checks = $"Review: {row?.ReviewVerdict ?? "not recorded"} · QA ({row?.QaEnvironment ?? "TEST"}): " +
            (row?.QaPassed switch { true => "passed", false => "failed", _ => "not recorded" }) +
            $" · Checks: {row?.GitHubChecks ?? "not recorded"}";
        var actions = WorkerActionRegistry.For(state, order.FindIndex(i => i.TaskId == id), order.Count, ready, pr, environment,
            item is { Status: "dispatched", DispatchedLeaseId: null } && lease == null, held: work?.Held == true,
            pinned: item?.Status == "queued" && !string.IsNullOrWhiteSpace(item.TargetLaneId) && lease == null)
            .Select(a => a with { Api = a.Api.Replace("{taskId}", id.ToString()) }).ToArray();
        // Exclude lease heartbeats, but bind a confirmation to the exact run, stage and evidence.
        var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            id, project, state, stage, requiredRole, environment, task.Status, task.ClaimedBy, task.ClaimedAt, task.WorkerBlocked,
            Lease = lease?.Id, lease?.AcquiredAt, lane?.Phase, row?.UpdatedAt, work?.Decision, pr, checks, commit,
            item?.DispatchedLeaseId, item?.TargetMachineId, item?.TargetLaneId,
            Item = item?.Id, QueueStatus = item?.Status, QueueUpdate = item?.UpdatedAt.Ticks, Brief = brief?.UpdatedAt,
            Order = item?.Status is "queued" or "removed" ? order.Select(i => i.Id) : null
        })));
        var controls = new WorkerControls(id, project, state, version, environment, pr, checks, commit, actions)
        {
            Work = work, RequiredRole = requiredRole,
            YourTurn = work?.Decision is { } decision ? decision.Actor == FleetActor.Owner : WorkerActionRegistry.IsOwnerTurn(state)
        };
        return new(controls, task, row, item, order, brief, stage, ready);
    }

    public async Task<WorkerResult> ExecuteAsync(int id, string action, WorkerCommand request, CancellationToken ct = default)
    {
        // AssignmentStore owns a separate SQLite transaction. Read lane inventory before taking the writer lock.
        WorkerLane[] lanes = action == "reassign" ? await LanesAsync((await GetAsync(id, ct)).ProjectId, ct) : [];
        // Match dispatch lock order, including implicit queue changes such as reopen.
        return await queue.WithGate(() => ExecuteUnderGateAsync(id, action, request, lanes, ct), ct);
    }

    private async Task<WorkerResult> ExecuteUnderGateAsync(int id, string action, WorkerCommand request,
        WorkerLane[] lanes, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var s = await ReadAsync(db, id, ct);
        var view = s.Controls;
        var now = clock.GetUtcNow().UtcDateTime;
        WorkerResult Stale() => new($"Card #{id} moved to {view.State}. Refreshed.", true);
        if (action == "approve" && view.Work?.Decision is { DeployBlocked: true, StuckReason: { } blocked })
            throw new ValidationException(blocked);
        if (request.Version != view.Version) return Stale();
        var choice = view.Actions.SingleOrDefault(a => a.Id == action);
        if (action != "undo" && choice == null) throw new ValidationException("Action unavailable for this card.");
        if (choice?.DisabledReason is string reason) throw new ValidationException(reason);

        var index = s.Order.FindIndex(i => i.TaskId == id);
        var message = choice?.Label ?? "Undid queue change";
        var kind = "owner-" + action;
        string? detail = null;
        var record = true;
        switch (action)
        {
            case "undo":
                var last = await db.FleetCardEvents.Where(e => e.TaskId == id).OrderByDescending(e => e.Id).FirstOrDefaultAsync(ct);
                if (last == null || last.Id != request.UndoEventId || last.Detail == null ||
                    !WorkerActionRegistry.CanUndo(last.Kind) ||
                    now >= last.CreatedAt.AddSeconds(8)) throw new ValidationException("Undo expired or already used.");
                var undo = JsonSerializer.Deserialize<UndoData>(last.Detail)!;
                if (undo.Version != view.Version || s.Item?.Id != undo.ItemId) return Stale();
                Position(s, undo.Index, now);
                break;
            case "top":
            case "up":
            case "down":
            case "remove":
                Position(s, action switch { "top" => 0, "up" => index - 1, "down" => index + 1, _ => -1 }, now);
                await db.SaveChangesWithAuditAsync(Owner, ct);
                detail = JsonSerializer.Serialize(new UndoData(s.Item!.Id, index, (await ReadAsync(db, id, ct)).Controls.Version));
                message = action switch { "remove" => "Removed from queue", "top" => "Moved to top", "up" => "Moved up", _ => "Moved down" };
                break;
            case "unpin":
                s.Item!.TargetLaneId = null;
                s.Item.UpdatedAt = now;
                message = "Unpinned lane";
                break;
            case "take":
                await TaskService.ClaimInContextAsync(db, id, Owner, now, ttl.Value, false, ct);
                if (index >= 0) Position(s, -1, now);
                message = "Claimed";
                break;
            case "release":
                await TaskService.ReleaseInContextAsync(db, id, Owner, ct);
                message = "Released";
                if (index >= 0 || !s.Ready) break;
                goto case "send";
            case "send":
                await queue.TrackAddAsync(db, view.ProjectId, [id], new(null, null, null), s.Stage,
                    FleetPipelineStages.RoleFor(s.Stage), Owner, s.Pipeline?.LastHandoffId, ct);
                if (s.Brief != null) await FleetCardEventStore.TrackChecklistAsync(db, id, s.Brief.DoneWhen, ct);
                message = action == "send" ? "Sent to fleet" : "Released to queue";
                break;
            case "reassign":
            case "retry":
            case "stop":
                if (action == "reassign")
                {
                    var target = lanes.FirstOrDefault(l => l.MachineId == request.MachineId && l.Name == request.LaneId)
                        ?? throw new ValidationException("Choose an available lane assigned to this project.");
                    if (target.DisabledReason(view.RequiredRole) is string mismatch)
                        throw new ValidationException(mismatch);
                }
                await FleetLeaseStore.ReleaseForHandoffAsync(db, id, now, ct, ownerStop: action is "stop" or "reassign");
                if (s.Card.WorkerBlocked)
                {
                    s.Card.WorkerBlocked = false;
                    s.Card.StallRetryCount = 0;
                    s.Card.UpdatedAt = now;
                }
                if (s.Item?.Status == "dispatched")
                    await FleetWorkQueueStore.RestorePreviousStatusAsync(db, s.Item, ct);
                await FleetWorkQueueStore.TrackEnqueueAtTopAsync(db, view.ProjectId, id, s.Stage,
                    view.RequiredRole, s.Pipeline?.LastHandoffId,
                    action == "reassign" ? request.MachineId : null, Owner, ct, now, false);
                var queued = db.FleetWorkQueueItems.Local.Single(i => i.TaskId == id && i.Status == "queued");
                if (action == "reassign")
                {
                    queued.TargetMachineId = request.MachineId;
                    queued.TargetLaneId = request.LaneId;
                    queued.TargetEngine = null;
                    message = $"Reassigned to {request.MachineId} › {request.LaneId}";
                }
                else message = action == "stop" ? "Stopped and requeued" : "Retried";
                break;
            case "approve":
                await pipeline.ApproveDeployInContextAsync(db, id, new(Owner, request.OwnerApproved), ct);
                record = false;
                message = "Deploy approved";
                break;
            case "reopen":
                await TaskService.ChangeStatusInContextAsync(db, id, WorkStatus.Todo, Owner, ct);
                // The pipeline reopen hook already records the requeue in this transaction.
                record = !db.ChangeTracker.Entries<FleetCardEvent>().Any(e => e.Entity.TaskId == id);
                message = "Reopened";
                break;
            case "review": message = "Opened PR"; break;
            case "log": message = "Opened log"; break;
            case "evidence": message = "Viewed evidence"; break;
            default: throw new ValidationException("Unknown worker action.");
        }

        var entry = new FleetCardEvent { TaskId = id, Kind = kind, Actor = Owner,
            Message = $"{message} by {Owner}", Detail = detail, CreatedAt = now };
        if (record) db.FleetCardEvents.Add(entry);
        await db.SaveChangesWithAuditAsync(Owner, ct);
        await tx.CommitAsync(ct);
        return new(message, UndoEventId: choice?.Undo == true ? entry.Id : null,
            UndoUntil: choice?.Undo == true ? now.AddSeconds(8) : null,
            Log: action == "log" ? s.Card.LastWorkerLog ?? "No worker log reported." : null);
    }

    private static void Position(Snapshot s, int index, DateTime now)
    {
        var item = s.Item!;
        s.Order.Remove(item);
        FleetWorkQueueStore.Mark(item, index < 0 ? "removed" : "queued", now);
        if (index >= 0) s.Order.Insert(index, item);
        for (var i = 0; i < s.Order.Count; i++)
        {
            if (s.Order[i].Position == i + 1) continue;
            s.Order[i].Position = i + 1;
            s.Order[i].UpdatedAt = now;
        }
    }
}
