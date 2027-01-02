using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow.Services;

public sealed class FleetLeaseStore(
    IDbContextFactory<AppDbContext> factory, TimeProvider clock, FleetAssignmentStore assignments,
    IServiceProvider? services = null)
{
    private FleetWorkQueueStore? Queue => services?.GetService<FleetWorkQueueStore>();
    private FleetHandoffPipelineService? Pipeline => services?.GetService<FleetHandoffPipelineService>();
    private FleetCardEventStore? Events => services?.GetService<FleetCardEventStore>();

    public async Task<FleetTaskLeaseView?> GetAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var (projectId, _) = await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        await ExpireStaleAsync(db, ct);
        var lease = await db.FleetTaskLeases.AsNoTracking().FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        return lease == null ? null : ToView(lease, projectId);
    }

    public async Task<IReadOnlyList<FleetTaskLeaseView>> ListActiveAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await ExpireStaleAsync(db, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var rows = await (
            from lease in db.FleetTaskLeases.AsNoTracking()
            join task in db.Tasks.AsNoTracking() on lease.TaskId equals task.Id
            where lease.ExpiresAt > now
            select new { lease, task.Feature.ProjectId }).ToListAsync(ct);
        return rows.Select(r => ToView(r.lease, r.ProjectId)).ToArray();
    }

    public Task<FleetTaskLeaseView> AcquireAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(() => AcquireOnceAsync(taskId, write, false, ct), ct);

    internal Task<FleetTaskLeaseView> DispatchAsync(int taskId, FleetLeaseWrite write, CancellationToken ct) =>
        SqliteConcurrency.ExecuteWithRetryAsync(() => AcquireOnceAsync(taskId, write, true, ct), ct);

    private async Task<FleetTaskLeaseView> AcquireOnceAsync(int taskId, FleetLeaseWrite write, bool dispatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        var machineId = FleetAssignmentStore.NormalizeMachineId(write.MachineId);
        var laneId = FleetCoordination.NormalizeLaneId(write.LaneId);
        var provider = FleetCoordination.NormalizeProvider(write.Provider);
        var ttl = FleetCoordination.NormalizeTtl(write.TtlSeconds);

        await EnsureEligibleAsync(taskId, machineId, ct);

        await using var db = await factory.CreateDbContextAsync(ct);
        var (projectId, _) = await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        await ExpireStaleAsync(db, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (existing != null && existing.ExpiresAt > now && !SameHolder(existing, machineId, laneId))
            throw new FleetLeaseConflictException(ToView(existing, projectId));

        var claimedNow = existing == null || existing.ExpiresAt <= now || !SameHolder(existing, machineId, laneId);
        if (existing == null)
        {
            if (!dispatch)
                await CheckStopAsync(db, taskId, $"{machineId}/{laneId}", ct);
            existing = new FleetTaskLease { TaskId = taskId, MachineId = machineId, LaneId = laneId };
            db.FleetTaskLeases.Add(existing);
            existing.AcquiredAt = now;
        }
        else if (!SameHolder(existing, machineId, laneId) || existing.ExpiresAt <= now)
        {
            if (!SameHolder(existing, machineId, laneId) || existing.ExpiresAt <= now)
                Archive(db, existing, now, existing.ExpiresAt <= now ? "expired" : "replaced");
            existing.AcquiredAt = now;
        }

        existing.MachineId = machineId;
        existing.LaneId = laneId;
        existing.Provider = provider;
        existing.TtlSeconds = ttl;
        existing.HeartbeatAt = now;
        existing.ExpiresAt = now.AddSeconds(ttl);
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        await tx.CommitAsync(ct);
        if (claimedNow && Events != null)
            await Events.TryRecordAsync(taskId, FleetCardEventKinds.Claimed, $"{machineId}/{laneId}",
                $"Claimed by {laneId} on {machineId}.", machineId, laneId, null, ct);
        return ToView(existing, projectId);
    }

    public Task<FleetLeaseHeartbeatResult> HeartbeatAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(() => HeartbeatOnceAsync(taskId, write, ct), ct);

    private async Task<FleetLeaseHeartbeatResult> HeartbeatOnceAsync(int taskId, FleetLeaseWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        var machineId = FleetAssignmentStore.NormalizeMachineId(write.MachineId);
        var laneId = FleetCoordination.NormalizeLaneId(write.LaneId);

        await using var db = await factory.CreateDbContextAsync(ct);
        var (projectId, _) = await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        await ExpireStaleAsync(db, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (existing == null)
            await CheckStopAsync(db, taskId, $"{machineId}/{laneId}", ct);
        if (existing == null || existing.ExpiresAt <= now)
            throw new ValidationException($"Task {taskId} has no active lease to renew.");
        if (!SameHolder(existing, machineId, laneId))
            throw new FleetLeaseConflictException(ToView(existing, projectId));

        if (write.RateLimited)
        {
            Archive(db, existing, now, "rateLimited");
            db.FleetTaskLeases.Remove(existing);
            await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
            await tx.CommitAsync(ct);
            if (Queue != null)
                await Queue.OnLeaseExpiredAsync(taskId, ct);
            return new(null, true, $"Lease released because {machineId}/{laneId} reported a provider rate limit.");
        }

        var ttl = write.TtlSeconds is int requested ? FleetCoordination.NormalizeTtl(requested) : existing.TtlSeconds;
        existing.TtlSeconds = ttl;
        existing.HeartbeatAt = now;
        existing.ExpiresAt = now.AddSeconds(ttl);
        if (!string.IsNullOrWhiteSpace(write.Provider))
            existing.Provider = FleetCoordination.NormalizeProvider(write.Provider);
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        await tx.CommitAsync(ct);
        return new(ToView(existing, projectId), false, null);
    }

    public Task ReleaseAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(() => ReleaseOnceAsync(taskId, write, ct), ct);

    public Task RollbackAsync(FleetLaneStatus lane, CancellationToken ct = default)
    {
        if (lane.CurrentTaskId is not int taskId || lane.LeaseId is not int leaseId)
            throw new ValidationException("Retry requires an active claim.");
        return SqliteConcurrency.ExecuteWithRetryAsync(() => ReleaseOnceAsync(taskId,
            new(lane.MachineId, lane.LaneId, Rollback: true), ct, expectedLeaseId: leaseId), ct);
    }

    internal Task<FleetTaskLeaseView?> ReleaseAssignmentAsync(FleetAssignRequest request, string actor, CancellationToken ct) =>
        ReleaseOnceAsync(request.TaskId, new(request.MachineId ?? "", request.LaneId ?? "", Reason: request.Reason, LeaseId: request.LeaseId), ct, actor);

    private async Task<FleetTaskLeaseView?> ReleaseOnceAsync(int taskId, FleetLeaseWrite write,
        CancellationToken ct, string? unassignActor = null, int? expectedLeaseId = null)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await factory.CreateDbContextAsync(ct);
        string machineId, laneId;
        FleetTaskLeaseView? released;
        bool expired;
        // Read the current owner after reserving the SQLite writer. The lease, history,
        // matching claim and optional assignment all change together, including their audit.
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var task = await db.Tasks.Include(t => t.Feature).FirstOrDefaultAsync(t => t.Id == taskId, ct)
                ?? throw new TaskNotFoundException(taskId);
            var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
            if (write.LeaseId != null && existing?.Id != write.LeaseId)
                return null; // Late cleanup must never release a replacement on the same lane.
            if (expectedLeaseId != null && (existing?.Id != expectedLeaseId || existing.ExpiresAt <= clock.GetUtcNow().UtcDateTime))
                throw new ValidationException("This claim changed. Refresh the lane before retrying.");
            machineId = unassignActor != null && (string.IsNullOrWhiteSpace(write.MachineId)
                || string.Equals(write.MachineId.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
                ? existing?.MachineId ?? ""
                : FleetAssignmentStore.NormalizeMachineId(write.MachineId);
            laneId = unassignActor != null && string.IsNullOrWhiteSpace(write.LaneId)
                ? existing?.LaneId ?? ""
                : FleetCoordination.NormalizeLaneId(write.LaneId);
            if (existing != null && !SameHolder(existing, machineId, laneId))
                throw new FleetLeaseConflictException(ToView(existing, task.Feature.ProjectId));

            var now = clock.GetUtcNow().UtcDateTime;
            expired = existing != null && existing.ExpiresAt <= now;
            released = existing == null ? null : ToView(existing, task.Feature.ProjectId);
            if (existing != null)
            {
                Archive(db, existing, now, expired ? "expired" : write.Transfer ? "transferred" : "released");
                db.FleetTaskLeases.Remove(existing);
            }
            if (!write.Transfer && (existing != null || unassignActor != null))
                ClearOutgoingAssignment(db, task, machineId, laneId, unassignActor, now);
            await db.SaveChangesWithAuditAsync(unassignActor ?? $"{machineId}/{laneId}", ct);
            var advanced = released != null && !expired && !write.Rollback && !write.Transfer && !write.Advance && !write.FailedRelease
                && Pipeline is { } pipeline && await pipeline.TryAdvanceReleasedPacketAsync(db, taskId, ct);
            await tx.CommitAsync(ct);
            if (advanced) return released;
        }
        if (released == null) return null;
        if (expired)
        {
            if (Queue != null) await Queue.OnLeaseExpiredAsync(taskId, ct);
            if (Events != null) await Events.TryRecordAsync(taskId, FleetCardEventKinds.LeaseExpired, $"{machineId}/{laneId}",
                $"Lease expired for {laneId} on {machineId}.", machineId, laneId, null, ct);
            return released;
        }
        if (write.Rollback)
        {
            // Compensation after a failed claim is not a successful completion. Keep the
            // owner-queued card queued at its original position, and put the board
            // status back even when the card was never queued.
            if (Queue != null)
                await Queue.OnClaimRolledBackAsync(taskId, ct);
            await RestoreRolledBackCardAsync(taskId, machineId, laneId, ct);
            return released;
        }

        if (Queue != null)
        {
            if (write.Transfer)
            {
                // The owner is moving this card to another lane. Keep the queue item
                // dispatched; the replacement assign updates the lane and lease.
            }
            else if (write.Advance)
            {
                await Queue.OnCardFinishedAsync(taskId, ct);
            }
            else if (write.FailedRelease)
            {
                // A build that already posted a packet and moved to Review stays put.
                // Requeue would treat Review as a finished build and drop the item.
                if (!await Queue.ShouldLeaveReviewedItemAsync(taskId, ct))
                    await Queue.OnLeaseReleasedAsync(taskId, ct);
            }
            else
            {
                if (Pipeline != null && await Pipeline.IsPipelineCardAsync(taskId, ct))
                {
                    if (await Pipeline.HasCompletedPacketAsync(taskId, ct))
                        await Pipeline.OnReleasedAsync(taskId, ct);
                    else
                        await Queue.OnLeaseReleasedAsync(taskId, ct);
                }
                else
                {
                    var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
                    if (task is { Status: WorkStatus.Done or WorkStatus.Review })
                        await Queue.OnCardFinishedAsync(taskId, ct);
                    else
                        await Queue.OnLeaseReleasedAsync(taskId, ct);
                }
            }
        }
        return released;
    }

    internal const string OwnerStop = "stopped by owner";

    // Inspect the latest archive for the whole card before matching the holder.
    // Even a later ordinary expiry on another lane supersedes an owner stop.
    internal static async Task CheckStopAsync(AppDbContext db, int taskId, string? actor, CancellationToken ct)
    {
        if (FleetHolderLabel(actor) == null) return;
        var last = await db.FleetTaskLeaseHistories.AsNoTracking()
            .Where(h => h.TaskId == taskId && !db.FleetTaskLeases.Any(l => l.TaskId == taskId))
            .OrderByDescending(h => h.Id)
            .Select(h => new { h.EndReason, h.MachineId, h.LaneId }).FirstOrDefaultAsync(ct);
        if (last?.EndReason == OwnerStop && IsOutgoingHolder(actor, last.MachineId, last.LaneId))
            throw new FleetLeaseRevokedException();
    }

    internal static async Task ReleaseForHandoffAsync(AppDbContext db, int taskId, DateTime now, CancellationToken ct,
        bool ownerStop = false)
    {
        var lease = await db.FleetTaskLeases.SingleOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (lease is null) return;
        var task = await db.Tasks.Include(t => t.Feature).SingleAsync(t => t.Id == taskId, ct);
        Archive(db, lease, now, lease.ExpiresAt <= now ? "expired" : ownerStop ? OwnerStop : "released");
        db.FleetTaskLeases.Remove(lease);
        ClearOutgoingAssignment(db, task, lease.MachineId, lease.LaneId, null, now);
    }

    private async Task RestoreRolledBackCardAsync(int taskId, string machineId, string laneId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (await db.FleetTaskLeases.AnyAsync(l => l.TaskId == taskId && l.ExpiresAt > now, ct))
            return;

        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null) return;

        var changed = false;
        if (task.Status == WorkStatus.InProgress)
        {
            var restore = await PreviousStatusForRollbackAsync(db, taskId, ct);
            if (restore is not (WorkStatus.Done or WorkStatus.Review) && restore != task.Status)
            {
                task.Status = restore;
                changed = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(task.ClaimedBy))
        {
            task.ClaimedBy = null;
            task.ClaimedAt = null;
            changed = true;
        }

        if (!changed) return;
        task.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
    }

    private async Task<WorkStatus> PreviousStatusForRollbackAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        var queued = await db.FleetWorkQueueItems.AsNoTracking()
            .Where(i => i.TaskId == taskId && i.PreviousStatus != null)
            .OrderByDescending(i => i.UpdatedAt).ThenByDescending(i => i.Id)
            .Select(i => i.PreviousStatus)
            .FirstOrDefaultAsync(ct);
        if (queued is int previous
            && Enum.IsDefined(typeof(WorkStatus), previous)
            && (WorkStatus)previous is not (WorkStatus.Done or WorkStatus.Review or WorkStatus.InProgress))
            return (WorkStatus)previous;

        var acquiredAt = await db.FleetTaskLeaseHistories.AsNoTracking()
            .Where(h => h.TaskId == taskId)
            .OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id)
            .Select(h => (DateTime?)h.AcquiredAt)
            .FirstOrDefaultAsync(ct);
        var change = await db.ActivityEvents.AsNoTracking()
            .Where(e => e.EntityType == "Task" && e.EntityId == taskId && e.EventType == "TaskStatusChanged")
            .OrderByDescending(e => e.Id)
            .Select(e => new { e.CreatedAt, e.BeforeJson, e.AfterJson })
            .FirstOrDefaultAsync(ct);
        if (change != null
            && acquiredAt is DateTime acquired
            && change.CreatedAt >= acquired.AddSeconds(-2)
            && TryReadStatus(change.AfterJson, out var after)
            && after == WorkStatus.InProgress
            && TryReadStatus(change.BeforeJson, out var before)
            && before is WorkStatus.Backlog or WorkStatus.Todo)
            return before;

        // The claim started work from Todo, or no earlier board status was recorded.
        return change != null
            && acquiredAt is DateTime started
            && change.CreatedAt >= started.AddSeconds(-2)
            ? WorkStatus.Todo
            : WorkStatus.InProgress;
    }

    private static bool TryReadStatus(string? json, out WorkStatus status)
    {
        status = default;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Status", out var value)
                && !doc.RootElement.TryGetProperty("status", out value))
                return false;
            return Enum.TryParse(value.GetString(), ignoreCase: true, out status);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<FleetTaskLeaseHistoryView>> ListHistoryAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        var rows = await db.FleetTaskLeaseHistories.AsNoTracking()
            .Where(h => h.TaskId == taskId)
            .OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id)
            .ToListAsync(ct);
        return rows.Select(h => new FleetTaskLeaseHistoryView(
            h.Id, h.TaskId, h.MachineId, h.LaneId, h.Provider, h.TtlSeconds,
            h.AcquiredAt, h.HeartbeatAt, h.ExpiresAt, h.EndedAt, h.EndReason)).ToArray();
    }

    private async Task ExpireStaleAsync(AppDbContext db, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var stale = await db.FleetTaskLeases.Where(l => l.ExpiresAt <= now).ToListAsync(ct);
        if (stale.Count == 0) return;

        // A heartbeat can renew a lease after this query. Reload and delete only rows
        // whose persisted expiry is still stale; ExpiresAt is a concurrency token so a
        // renewal between reload and delete fails the write instead of dropping a live lease.
        var stillStale = new List<FleetTaskLease>();
        foreach (var lease in stale)
        {
            await db.Entry(lease).ReloadAsync(ct);
            if (db.Entry(lease).State == EntityState.Detached) continue;
            if (lease.ExpiresAt <= now) stillStale.Add(lease);
        }
        if (stillStale.Count == 0) return;

        foreach (var lease in stillStale)
            Archive(db, lease, now, "expired");
        db.FleetTaskLeases.RemoveRange(stillStale);
        try
        {
            await db.SaveChangesWithAuditAsync("fleet-lease-expiry", ct);
            if (Queue != null)
            {
                foreach (var lease in stillStale)
                    await Queue.OnLeaseExpiredAsync(lease.TaskId, ct);
            }
            if (Events != null)
            {
                foreach (var lease in stillStale)
                    await Events.TryRecordAsync(lease.TaskId, FleetCardEventKinds.LeaseExpired, $"{lease.MachineId}/{lease.LaneId}",
                        $"Lease expired for {lease.LaneId} on {lease.MachineId}.", lease.MachineId, lease.LaneId, null, ct);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            // SaveChangesWithAuditAsync keeps Added entities for retry. Detach the failed
            // expiry batch, including archived history, so a later save on this context
            // cannot insert phantom expired rows for a lease that was renewed.
            foreach (var entry in db.ChangeTracker.Entries().ToList())
            {
                if (entry.Entity is FleetTaskLease or FleetTaskLeaseHistory)
                    entry.State = EntityState.Detached;
            }
        }
    }

    private static bool SameHolder(FleetTaskLease lease, string machineId, string laneId) =>
        string.Equals(lease.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(lease.LaneId, laneId, StringComparison.OrdinalIgnoreCase);

    internal static FleetTaskLeaseView ToView(FleetTaskLease lease, int projectId) =>
        new(lease.Id, lease.TaskId, projectId, lease.MachineId, lease.LaneId, lease.Provider,
            lease.TtlSeconds, lease.AcquiredAt, lease.HeartbeatAt, lease.ExpiresAt);

    private async Task EnsureEligibleAsync(int taskId, string machineId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.Id, t.Feature.ProjectId, t.AssignedRole, t.RequiredCapabilities, t.PreferredCli })
            .FirstOrDefaultAsync(ct);
        if (task == null) throw new TaskNotFoundException(taskId);

        var card = new FleetCardRouting(
            task.Id, task.ProjectId, FleetRouting.NormalizeRole(task.AssignedRole),
            FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
            string.IsNullOrWhiteSpace(task.PreferredCli) ? null : FleetRouting.OptionalCli(task.PreferredCli));
        if (card.AssignedRole == FleetRouting.DefaultRole && card.RequiredCapabilities.Count == 0)
            return;

        var machine = await assignments.GetMachineAsync(machineId, ct);
        var assignment = (await assignments.ListAsync(task.ProjectId, machineId, ct)).FirstOrDefault();
        var eligibility = FleetRouting.Evaluate(
            machineId,
            machine?.Capabilities ?? [],
            machine?.Roles ?? [FleetRouting.DefaultRole],
            assignment?.Roles ?? [],
            machine?.PreferredCli,
            card);
        if (!eligibility.Eligible)
            throw new ValidationException(string.Join(" ", eligibility.Reasons));
    }

    private static void ClearOutgoingAssignment(AppDbContext db, TaskItem task, string machineId, string laneId,
        string? unassignActor, DateTime now)
    {
        // Expiry can remove the lease before an owner releases a reservation.
        // Use the persisted Fleet label only when neither ID was supplied.
        var storedHolder = unassignActor != null && machineId.Length == 0 && laneId.Length == 0
            ? FleetHolderLabel(task.Assignee) ?? FleetHolderLabel(task.ClaimedBy)
            : null;
        bool Matches(string? holder) => storedHolder != null
            ? string.Equals(holder, storedHolder, StringComparison.OrdinalIgnoreCase)
            : IsOutgoingHolder(holder, machineId, laneId);

        if (Matches(task.ClaimedBy))
        {
            var before = TaskService.TaskActivitySnapshot(task);
            var holder = task.ClaimedBy;
            task.ClaimedBy = null;
            task.ClaimedAt = null;
            task.LeaseExpiresAt = null;
            task.UpdatedAt = now;
            TaskService.AddActivityEvent(db, task.Feature.ProjectId, "Task", task.Id, unassignActor ?? holder,
                "TaskReleased", before, TaskService.TaskActivitySnapshot(task), $"Task '{task.Name}' released by {holder}");
        }
        if (unassignActor != null && Matches(task.Assignee))
        {
            var before = TaskService.TaskActivitySnapshot(task);
            task.Assignee = null;
            task.UpdatedAt = now;
            db.TaskComments.Add(new TaskComment { TaskItemId = task.Id, Text = "Unassigned",
                Author = unassignActor, Type = CommentType.AssigneeChange, CreatedAt = now });
            TaskService.AddActivityEvent(db, task.Feature.ProjectId, "Task", task.Id, unassignActor,
                "TaskUpdated", before, TaskService.TaskActivitySnapshot(task), $"Task '{task.Name}' unassigned");
        }
    }

    private static string? FleetHolderLabel(string? holder)
    {
        if (holder?.Split(" · ") is [{ Length: > 0 }, _, { Length: > 0 }]) return holder;
        return holder?.Split('/', 2) is [var machine, { Length: > 0 }]
            && FleetAssignmentStore.TryNormalizeMachineId(machine, out _) ? holder : null;
    }

    internal static bool IsOutgoingHolder(string? claimedBy, string? machineId, string? laneId)
    {
        if (machineId is not { Length: > 3 } || string.IsNullOrWhiteSpace(laneId)) return false;
        if (claimedBy?.Split(" · ") is [var name, _, var lane])
            return string.Equals(name, machineId[3..], StringComparison.OrdinalIgnoreCase)
                && string.Equals(lane, laneId, StringComparison.OrdinalIgnoreCase);
        return string.Equals(claimedBy, $"{machineId}/{laneId}", StringComparison.OrdinalIgnoreCase);
    }

    private static void Archive(AppDbContext db, FleetTaskLease lease, DateTime endedAt, string reason)
    {
        db.FleetTaskLeaseHistories.Add(new FleetTaskLeaseHistory
        {
            TaskId = lease.TaskId,
            MachineId = lease.MachineId,
            LaneId = lease.LaneId,
            Provider = lease.Provider,
            TtlSeconds = lease.TtlSeconds,
            AcquiredAt = lease.AcquiredAt,
            HeartbeatAt = lease.HeartbeatAt,
            ExpiresAt = lease.ExpiresAt,
            EndedAt = endedAt,
            EndReason = reason,
            LeaseId = lease.Id
        });
    }
}

public sealed record FleetTaskLeaseHistoryView(
    int Id, int TaskId, string MachineId, string LaneId, string? Provider, int TtlSeconds,
    DateTime AcquiredAt, DateTime HeartbeatAt, DateTime ExpiresAt, DateTime EndedAt, string EndReason);
