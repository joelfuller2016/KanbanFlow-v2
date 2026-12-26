using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed class FleetLeaseStore(IDbContextFactory<AppDbContext> factory, TimeProvider clock)
{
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
        ArgumentNullException.ThrowIfNull(write);
        var machineId = FleetAssignmentStore.NormalizeMachineId(write.MachineId);
        var laneId = FleetCoordination.NormalizeLaneId(write.LaneId);
        var provider = FleetCoordination.NormalizeProvider(write.Provider);
        var ttl = FleetCoordination.NormalizeTtl(write.TtlSeconds);

        await using var db = await factory.CreateDbContextAsync(ct);
        var (projectId, _) = await FleetCoordination.RequireTaskAsync(db, taskId, ct);
        await ExpireStaleAsync(db, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.FleetTaskLeases.FirstOrDefaultAsync(l => l.TaskId == taskId, ct);
        if (existing != null && existing.ExpiresAt > now && !SameHolder(existing, machineId, laneId))
            throw new FleetLeaseConflictException(ToView(existing, projectId));

        if (existing == null)
        {
            existing = new FleetTaskLease { TaskId = taskId, MachineId = machineId, LaneId = laneId };
            db.FleetTaskLeases.Add(existing);
            existing.AcquiredAt = now;
        }
        else if (!SameHolder(existing, machineId, laneId) || existing.ExpiresAt <= now)
        {
            existing.AcquiredAt = now;
        }

        existing.MachineId = machineId;
        existing.LaneId = laneId;
        existing.Provider = provider;
        existing.TtlSeconds = ttl;
        existing.HeartbeatAt = now;
        existing.ExpiresAt = now.AddSeconds(ttl);
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        return ToView(existing, projectId);
    }

    public async Task<FleetLeaseHeartbeatResult> HeartbeatAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default)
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
            db.FleetTaskLeases.Remove(existing);
            await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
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

    public async Task ReleaseAsync(int taskId, FleetLeaseWrite write, CancellationToken ct = default)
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
        db.FleetTaskLeases.Remove(existing);
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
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

        db.FleetTaskLeases.RemoveRange(stillStale);
        try
        {
            await db.SaveChangesWithAuditAsync("fleet-lease-expiry", ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            foreach (var entry in db.ChangeTracker.Entries<FleetTaskLease>().ToList())
                entry.State = EntityState.Detached;
        }
    }

    private static bool SameHolder(FleetTaskLease lease, string machineId, string laneId) =>
        string.Equals(lease.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(lease.LaneId, laneId, StringComparison.OrdinalIgnoreCase);

    private static FleetTaskLeaseView ToView(FleetTaskLease lease, int projectId) =>
        new(lease.Id, lease.TaskId, projectId, lease.MachineId, lease.LaneId, lease.Provider,
            lease.TtlSeconds, lease.AcquiredAt, lease.HeartbeatAt, lease.ExpiresAt);
}
