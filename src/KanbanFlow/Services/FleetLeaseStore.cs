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
    /// <summary>The end reason of a lease whose assignment failed. Its work never began, so it says nothing about the slot.</summary>
    public const string RolledBack = "rolledBack";
    private const string Transferred = "transferred";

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

    public async Task<FleetTaskLeaseView> AcquireAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default)
    {
        var taken = await TakeAsync(taskId, write, ct);
        await PublishClaimAsync(taken);
        return taken.Lease;
    }

    internal Task PublishClaimAsync(FleetLeaseAcquisition taken)
    {
        var lease = taken.Lease;
        return taken.Before == null && Events != null
            ? Events.RecordStoredAsync(lease.TaskId, FleetCardEventKinds.Claimed, $"{lease.MachineId}/{lease.LaneId}",
                $"Claimed by {lease.LaneId} on {lease.MachineId}.", lease.MachineId, lease.LaneId)
            : Task.CompletedTask;
    }

    /// <summary>
    /// Acquires the lease and tells what it was before. The same write that changes the row decides that, so a caller that
    /// has to undo it takes back its own effect and never the lease of another caller.
    /// </summary>
    internal Task<FleetLeaseAcquisition> TakeAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(() => AcquireOnceAsync(taskId, write, ct), ct);

    private async Task<FleetLeaseAcquisition> AcquireOnceAsync(int taskId, FleetLeaseWrite write, CancellationToken ct)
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
        // This takes the write lock before the row is read, so no other caller can take or renew the lease in between.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (existing != null && existing.ExpiresAt > now && !SameHolder(existing, machineId, laneId))
            throw new FleetLeaseConflictException(ToView(existing, projectId));

        var claimedNow = existing == null || existing.ExpiresAt <= now || !SameHolder(existing, machineId, laneId);
        var before = claimedNow ? null : ToView(existing!, projectId);
        if (existing == null)
        {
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
        existing.Revision = NextRevision();
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        await transaction.CommitAsync(ct);
        return new(ToView(existing, projectId), before);
    }

    /// <summary>
    /// Takes back what a failed assignment did to the lease: a renewed lease gets its earlier times, and a new one goes. Does
    /// nothing when the lease was renewed, released or replaced since, because then it is another caller's. The card and
    /// its queue item stay as they are. Returns whether it changed the lease.
    /// </summary>
    internal Task<bool> UndoAsync(FleetLeaseAcquisition taken, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(async () =>
        {
            var lease = taken.Lease;
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var row = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == lease.TaskId, ct);
            if (row is null || !IsStill(row, lease)) return false;
            if (taken.Before is { } before)
            {
                (row.Provider, row.TtlSeconds, row.HeartbeatAt, row.ExpiresAt, row.Revision) =
                    (before.Provider, before.TtlSeconds, before.HeartbeatAt, before.ExpiresAt, before.Revision);
            }
            else
            {
                Archive(db, row, clock.GetUtcNow().UtcDateTime, RolledBack);
                db.FleetTaskLeases.Remove(row);
            }
            await db.SaveChangesWithAuditAsync($"{lease.MachineId}/{lease.LaneId}", ct);
            await transaction.CommitAsync(ct);
            return true;
        }, ct);

    /// <summary>Whether the lane still holds the lease that it got then. It can have been renewed since.</summary>
    internal async Task<bool> IsHeldAsync(FleetTaskLeaseView lease, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.FleetTaskLeases.AsNoTracking().FirstOrDefaultAsync(l => l.TaskId == lease.TaskId, ct) is { } row
            && row.Id == lease.Id && row.AcquiredAt == lease.AcquiredAt && SameHolder(row, lease.MachineId, lease.LaneId);
    }

    private static bool IsStill(FleetTaskLease row, FleetTaskLeaseView lease) => row.Id == lease.Id && row.Revision == lease.Revision && row.AcquiredAt == lease.AcquiredAt
        && row.HeartbeatAt == lease.HeartbeatAt && row.ExpiresAt == lease.ExpiresAt && SameHolder(row, lease.MachineId, lease.LaneId);

    /// <summary>A clock can stand still between two writes, and SQLite gives a removed row's id out again. So this is no counter.</summary>
    private static int NextRevision() => Random.Shared.Next(1, int.MaxValue);

    /// <summary>
    /// Ends the lease of a lane whose card moves to another lane. Returns it as it was then, with every renewal, or null when
    /// it had already ended.
    /// </summary>
    internal Task<FleetLeaseMove?> MoveOutAsync(FleetTaskLeaseView lease, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await ExpireStaleAsync(db, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var row = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == lease.TaskId, ct);
            if (row is null) return null;
            if (!SameHolder(row, lease.MachineId, lease.LaneId))
                throw new FleetLeaseConflictException(ToView(row, lease.ProjectId));
            var was = ToView(row, lease.ProjectId);
            var history = Archive(db, row, clock.GetUtcNow().UtcDateTime, Transferred);
            db.FleetTaskLeases.Remove(row);
            await db.SaveChangesWithAuditAsync($"{lease.MachineId}/{lease.LaneId}", ct);
            await transaction.CommitAsync(ct);
            return new FleetLeaseMove(was, history.Id);
        }, ct);

    /// <summary>
    /// Puts back a lease that a failed move took away. It is the same lease as before and not a new one, so the work under it
    /// stays the same run. Returns its id, or null when the card went on without it: another lane has or had it since, or the
    /// work was finished. Then the move stays in the history.
    /// </summary>
    /// <param name="attempt">The lease that the move itself took and gave up.</param>
    /// <param name="originalStatus">The card's status before the move.</param>
    internal Task<int?> RestoreMovedAsync(FleetLeaseMove move, FleetTaskLeaseView? attempt, WorkStatus originalStatus, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync<int?>(async () =>
        {
            var before = move.Lease;
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (await db.FleetTaskLeases.AnyAsync(l => l.TaskId == before.TaskId, ct)) return null;
            var since = await db.FleetTaskLeaseHistories.Where(h => h.TaskId == before.TaskId && h.Id >= move.HistoryId).ToListAsync(ct);
            var moved = since.SingleOrDefault(h => h.Id == move.HistoryId);
            if (since.Any(h => h != moved && !(attempt != null && h.LeaseId == attempt.Id && h.AcquiredAt == attempt.AcquiredAt && h.EndReason == RolledBack)))
                return null;
            var status = await db.Tasks.Where(t => t.Id == before.TaskId).Select(t => (WorkStatus?)t.Status).FirstOrDefaultAsync(ct);
            if (status is null || status != originalStatus && status is (WorkStatus.Done or WorkStatus.Review)) return null;
            // SQLite can have given the id of the removed row to another card's lease.
            var idTaken = await db.FleetTaskLeases.AnyAsync(l => l.Id == before.Id, ct);
            if (moved != null) db.FleetTaskLeaseHistories.Remove(moved);
            var lease = new FleetTaskLease
            {
                Id = idTaken ? 0 : before.Id, TaskId = before.TaskId, MachineId = before.MachineId, LaneId = before.LaneId, Provider = before.Provider,
                TtlSeconds = before.TtlSeconds, AcquiredAt = before.AcquiredAt, HeartbeatAt = before.HeartbeatAt, ExpiresAt = before.ExpiresAt, Revision = before.Revision
            };
            db.FleetTaskLeases.Add(lease);
            await db.SaveChangesWithAuditAsync($"{before.MachineId}/{before.LaneId}", ct);
            await transaction.CommitAsync(ct);
            return lease.Id;
        }, ct);

    /// <summary>Whether the latest non-rolled-back lease identifies the lane at the time of this claim.</summary>
    internal async Task<bool> HeldAtClaimAsync(int taskId, string machineId, string laneId, DateTime? claimedAt, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.FleetTaskLeases.AsNoTracking().FirstOrDefaultAsync(l => l.TaskId == taskId, ct) is { } lease)
            return SameHolder(lease, machineId, laneId) && claimedAt >= lease.AcquiredAt && claimedAt <= lease.ExpiresAt;
        return await db.FleetTaskLeaseHistories.AsNoTracking().Where(h => h.TaskId == taskId && h.EndReason != RolledBack)
                .OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id).FirstOrDefaultAsync(ct) is { } last
            && string.Equals(last.MachineId, machineId, StringComparison.OrdinalIgnoreCase) && string.Equals(last.LaneId, laneId, StringComparison.OrdinalIgnoreCase)
            && claimedAt >= last.AcquiredAt && claimedAt <= last.EndedAt && claimedAt <= last.ExpiresAt;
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
        // A renewal says something about the lease that it read, so nothing may change that lease in between.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (existing == null || existing.ExpiresAt <= now)
            throw new ValidationException($"Task {taskId} has no active lease to renew.");
        if (!SameHolder(existing, machineId, laneId))
            throw new FleetLeaseConflictException(ToView(existing, projectId));

        if (write.RateLimited)
        {
            Archive(db, existing, now, "rateLimited");
            db.FleetTaskLeases.Remove(existing);
            await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
            await transaction.CommitAsync(ct);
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
        existing.Revision = NextRevision();
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        await transaction.CommitAsync(ct);
        return new(ToView(existing, projectId), false, null);
    }

    public Task ReleaseAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(() => ReleaseOnceAsync(taskId, write, ct), ct);

    private async Task ReleaseOnceAsync(int taskId, FleetLeaseWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        var machineId = FleetAssignmentStore.NormalizeMachineId(write.MachineId);
        var laneId = FleetCoordination.NormalizeLaneId(write.LaneId);

        await using var db = await factory.CreateDbContextAsync(ct);
        var (projectId, _) = await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        await ExpireStaleAsync(db, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (existing == null) return;
        if (!SameHolder(existing, machineId, laneId))
            throw new FleetLeaseConflictException(ToView(existing, projectId));
        // A release without a finished packet requeues the same stage below, so EnsureReleaseAllowedAsync only decides
        // there, through HasCompletedPacketAsync, whether the stage advances. It never refuses the release.
        Archive(db, existing, clock.GetUtcNow().UtcDateTime, write.Rollback ? RolledBack : write.Transfer ? Transferred : "released");
        db.FleetTaskLeases.Remove(existing);
        if (!write.Transfer)
            await ClearOutgoingClaimAsync(db, ToView(existing, projectId), ct);
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        await transaction.CommitAsync(ct);
        if (write.Rollback)
        {
            // Compensation after a failed claim is not a successful completion. Keep the
            // owner-queued card queued at its original position, and put the board
            // status back even when the card was never queued.
            if (Queue != null)
                await Queue.OnClaimRolledBackAsync(taskId, ct);
            await RestoreRolledBackCardAsync(taskId, machineId, laneId, ct);
            return;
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
    }

    private async Task RestoreRolledBackCardAsync(int taskId, string machineId, string laneId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (await db.FleetTaskLeases.AnyAsync(l => l.TaskId == taskId && l.ExpiresAt > now, ct))
            return;

        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        // The lane's own claim is already gone, so a claim that is here now is another actor's, with the status it set.
        if (task is null || !string.IsNullOrWhiteSpace(task.ClaimedBy)) return;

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
                    await Events.RecordStoredAsync(lease.TaskId, FleetCardEventKinds.LeaseExpired, $"{lease.MachineId}/{lease.LaneId}",
                        $"Lease expired for {lease.LaneId} on {lease.MachineId}.", lease.MachineId, lease.LaneId);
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
            lease.TtlSeconds, lease.AcquiredAt, lease.HeartbeatAt, lease.ExpiresAt) { Revision = lease.Revision };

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

    private static async Task ClearOutgoingClaimAsync(AppDbContext db, FleetTaskLeaseView lease, CancellationToken ct)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == lease.TaskId, ct);
        if (task is null || !OwnsClaim(task.ClaimedBy, lease, TaskAssignmentState.Of(task))) return;
        task.ClaimedBy = null;
        task.ClaimedAt = null;
        task.LeaseExpiresAt = null;
        task.UpdatedAt = DateTime.UtcNow;
    }

    internal static bool OwnsClaim(string? claimedBy, FleetTaskLeaseView lease, TaskAssignmentState claim) =>
        OwnsClaim(claimedBy, lease.MachineId, lease.LaneId)
        || FleetSlotId.IsVm(lease.MachineId) && claim.LeaseExpiresAt == null
            && claim.ClaimedAt >= lease.AcquiredAt && claim.ClaimedAt <= lease.ExpiresAt
            && claimedBy?.StartsWith(lease.MachineId[3..] + " · ", StringComparison.OrdinalIgnoreCase) == true
            && OwnsClaim(claimedBy, "pc:" + lease.MachineId[3..], lease.LaneId);

    internal static bool OwnsClaim(string? claimedBy, string? machineId, string? laneId)
    {
        if (string.IsNullOrWhiteSpace(claimedBy) || string.IsNullOrWhiteSpace(machineId) || string.IsNullOrWhiteSpace(laneId)) return false;
        if (string.Equals(claimedBy, $"{machineId}/{laneId}", StringComparison.OrdinalIgnoreCase)) return true;
        var parts = claimedBy.Split(" · ", StringSplitOptions.TrimEntries);
        if (parts.Length != 3 || !string.Equals(parts[2], laneId, StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(parts[0], machineId, StringComparison.OrdinalIgnoreCase)
            || machineId.StartsWith("pc:", StringComparison.OrdinalIgnoreCase)
                && string.Equals(parts[0], machineId[3..], StringComparison.OrdinalIgnoreCase);
    }

    private static FleetTaskLeaseHistory Archive(AppDbContext db, FleetTaskLease lease, DateTime endedAt, string reason)
    {
        var history = new FleetTaskLeaseHistory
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
        };
        db.FleetTaskLeaseHistories.Add(history);
        return history;
    }
}

/// <summary>A lease that ended because its card moved, as it was then, and the history row that says so.</summary>
internal sealed record FleetLeaseMove(FleetTaskLeaseView Lease, int HistoryId);

/// <summary>A lease as an acquisition left it, with what it was before when that only renewed it.</summary>
internal sealed record FleetLeaseAcquisition(FleetTaskLeaseView Lease, FleetTaskLeaseView? Before);

public sealed record FleetTaskLeaseHistoryView(
    int Id, int TaskId, string MachineId, string LaneId, string? Provider, int TtlSeconds,
    DateTime AcquiredAt, DateTime HeartbeatAt, DateTime ExpiresAt, DateTime EndedAt, string EndReason);
