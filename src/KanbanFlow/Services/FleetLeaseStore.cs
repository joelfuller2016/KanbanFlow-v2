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

    public Task<FleetTaskLeaseView> AcquireAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(() => AcquireOnceAsync(taskId, write, ct), ct);

    private async Task<FleetTaskLeaseView> AcquireOnceAsync(int taskId, FleetLeaseWrite write, CancellationToken ct)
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
        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (existing != null && existing.ExpiresAt > now && !SameHolder(existing, machineId, laneId))
            throw new FleetLeaseConflictException(ToView(existing, projectId));

        var claimedNow = existing == null || existing.ExpiresAt <= now || !SameHolder(existing, machineId, laneId);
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
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        if (claimedNow && Events != null)
            await Events.TryRecordAsync(taskId, FleetCardEventKinds.Claimed, $"{machineId}/{laneId}",
                $"Claimed by {laneId} on {machineId}.", machineId, laneId, null, ct);
        return ToView(existing, projectId);
    }

    /// <summary>
    /// Puts back a lease that a failed assignment only renewed. It held the slot before and still does. A renewal by its
    /// holder since then stays.
    /// </summary>
    public async Task UndoRenewalAsync(FleetTaskLeaseView before, FleetTaskLeaseView renewed, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.FleetTaskLeases
            .Where(l => l.Id == renewed.Id && l.AcquiredAt == renewed.AcquiredAt && l.HeartbeatAt == renewed.HeartbeatAt && l.ExpiresAt == renewed.ExpiresAt)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Provider, before.Provider).SetProperty(l => l.TtlSeconds, before.TtlSeconds)
                .SetProperty(l => l.HeartbeatAt, before.HeartbeatAt).SetProperty(l => l.ExpiresAt, before.ExpiresAt), ct);
    }

    /// <summary>
    /// Puts back a lease that a failed transfer took away. It is the same lease as before and not a new one, so the work under
    /// it stays the same run. Does nothing when the card has a lease again.
    /// </summary>
    public Task RestoreTransferredAsync(FleetTaskLeaseView before, CancellationToken ct = default) =>
        SqliteConcurrency.ExecuteWithRetryAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            if (await db.FleetTaskLeases.AnyAsync(l => l.TaskId == before.TaskId, ct)) return;
            // SQLite can have given the id of the removed row to another card's lease.
            var idTaken = await db.FleetTaskLeases.AnyAsync(l => l.Id == before.Id, ct);
            db.FleetTaskLeaseHistories.RemoveRange(await db.FleetTaskLeaseHistories
                .Where(h => h.LeaseId == before.Id && h.TaskId == before.TaskId && h.AcquiredAt == before.AcquiredAt && h.EndReason == Transferred).ToListAsync(ct));
            db.FleetTaskLeases.Add(new FleetTaskLease
            {
                Id = idTaken ? 0 : before.Id, TaskId = before.TaskId, MachineId = before.MachineId, LaneId = before.LaneId, Provider = before.Provider,
                TtlSeconds = before.TtlSeconds, AcquiredAt = before.AcquiredAt, HeartbeatAt = before.HeartbeatAt, ExpiresAt = before.ExpiresAt
            });
            await db.SaveChangesWithAuditAsync($"{before.MachineId}/{before.LaneId}", ct);
        }, ct);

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
        var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (existing == null) return;
        if (!SameHolder(existing, machineId, laneId))
            throw new FleetLeaseConflictException(ToView(existing, projectId));
        if (!write.Rollback && !write.Transfer && !write.Advance && Pipeline != null)
            await Pipeline.EnsureReleaseAllowedAsync(taskId, ct);
        Archive(db, existing, clock.GetUtcNow().UtcDateTime, write.Rollback ? RolledBack : write.Transfer ? Transferred : "released");
        db.FleetTaskLeases.Remove(existing);
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        if (!write.Transfer)
            await ClearOutgoingClaimAsync(db, taskId, machineId, laneId, ct);
        if (Queue != null)
        {
            // Compensation after a failed claim is not a successful completion. Keep the
            // owner-queued card queued at its original position.
            if (write.Rollback)
                await Queue.OnClaimRolledBackAsync(taskId, ct);
            else if (write.Transfer)
            {
                // The owner is moving this card to another lane. Keep the queue item
                // dispatched; the replacement assign updates the lane and lease.
            }
            else if (write.Advance)
            {
                await Queue.OnCardFinishedAsync(taskId, ct);
            }
            else
            {
                if (Pipeline != null && await Pipeline.IsPipelineCardAsync(taskId, ct))
                    await Pipeline.OnReleasedAsync(taskId, ct);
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

    private static async Task ClearOutgoingClaimAsync(
        AppDbContext db, int taskId, string machineId, string laneId, CancellationToken ct)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null || string.IsNullOrWhiteSpace(task.ClaimedBy)) return;
        if (!IsOutgoingHolder(task.ClaimedBy, machineId, laneId)) return;
        task.ClaimedBy = null;
        task.ClaimedAt = null;
        task.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
    }

    private static bool IsOutgoingHolder(string claimedBy, string machineId, string laneId)
    {
        if (claimedBy.EndsWith(" · " + laneId, StringComparison.OrdinalIgnoreCase)) return true;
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
