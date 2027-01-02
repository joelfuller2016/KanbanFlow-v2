using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record WorkerLeaseState(
    int TaskId,
    string? ClaimedBy,
    DateTime? ClaimedAt,
    DateTime? LeaseExpiresAt,
    int StallRetryCount,
    bool WorkerBlocked,
    string Status,
    string? LastWorkerLog);

public sealed class WorkerLeaseService(
    IDbContextFactory<AppDbContext> factory,
    ITaskService tasks,
    FleetWorkerOptions options,
    TimeProvider clock)
{
    public async Task<WorkerLeaseState> AcquireAsync(int taskId, string actor, IReadOnlyList<string>? logLines, CancellationToken ct)
    {
        var trimmed = RequireActor(actor);
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.Include(t => t.Dependencies).ThenInclude(d => d.DependsOnTaskItem)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);

        if (task.WorkerBlocked)
            throw new ValidationException($"Task {taskId} is blocked after repeated stalls.");
        if (task.Status is not (WorkStatus.Todo or WorkStatus.Backlog or WorkStatus.InProgress))
            throw new ValidationException("Only Ready or Todo cards can be leased.");
        if (task.Status != WorkStatus.InProgress && TaskFilter.HasIncompleteBlockers(task))
            throw new ValidationException($"Task {taskId} is blocked by unfinished dependencies.");

        var now = clock.GetUtcNow().UtcDateTime;
        if (!string.IsNullOrWhiteSpace(task.ClaimedBy)
            && !ClaimPolicy.IsSameActor(task.ClaimedBy, trimmed)
            && task.LeaseExpiresAt is DateTime expiry && expiry > now)
            throw new TaskClaimConflictException(taskId, task.ClaimedBy, task.ClaimedAt);

        var previousStatus = task.Status;
        var previousClaimedBy = task.ClaimedBy;
        var previousClaimedAt = task.ClaimedAt;
        var previousLeaseExpiresAt = task.LeaseExpiresAt;
        var previousAssignee = task.Assignee;
        if (previousStatus is WorkStatus.Todo or WorkStatus.Backlog)
            await tasks.EnsureReadyToStartAsync(taskId, ct);

        var claimed = false;
        DateTime? expectedClaimedAt = null;
        string? claimedAssignee = null;
        var claimChangedAssignee = false;
        var committedStatusTransition = false;
        try
        {
            var claimedTask = await tasks.ClaimAsync(taskId, trimmed, ct, assignToActor: true);
            claimed = true;
            expectedClaimedAt = claimedTask.ClaimedAt;
            claimedAssignee = claimedTask.Assignee;
            claimChangedAssignee = !string.Equals(previousAssignee, claimedAssignee, StringComparison.Ordinal);
            // Start and lease persistence share one write transaction so a card moved to
            // Review, Done, or blocked after the claim cannot be reopened or leased.
            committedStatusTransition = await StartAndPersistLeaseAsync(taskId, trimmed, expectedClaimedAt, now, logLines, ct);
            return await ReadAsync(taskId, ct);
        }
        catch
        {
            if (claimed)
                // Compensation must still run when the request token is already cancelled.
                await RollbackAcquireAsync(taskId, trimmed, expectedClaimedAt, previousStatus, previousClaimedBy, previousClaimedAt, previousLeaseExpiresAt, previousAssignee, claimedAssignee, claimChangedAssignee, committedStatusTransition, CancellationToken.None);
            throw;
        }
    }

    public async Task<WorkerLeaseState> HeartbeatAsync(int taskId, string actor, IReadOnlyList<string>? logLines, CancellationToken ct)
    {
        var trimmed = RequireActor(actor);
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        await FleetLeaseStore.CheckStopAsync(db, taskId, trimmed, ct);
        if (!ClaimPolicy.IsSameActor(task.ClaimedBy, trimmed) || task.LeaseExpiresAt is null)
            throw new TaskClaimConflictException(taskId, task.ClaimedBy ?? "", task.ClaimedAt);

        var now = clock.GetUtcNow().UtcDateTime;
        if (task.LeaseExpiresAt <= now)
            throw new ValidationException($"Lease on task {taskId} has expired.");

        // Renew ClaimedAt, LeaseExpiresAt and the worker log in one audited save.
        // TaskService.ClaimAsync clears LeaseExpiresAt, so a cancel between that write
        // and PersistLeaseAsync would leave a 24-hour claim the sweeper cannot recover.
        await RenewLeaseAsync(taskId, trimmed, now, logLines, ct);
        return await ReadAsync(taskId, ct);
    }

    public async Task<WorkerLeaseState> FailAsync(int taskId, string actor, IReadOnlyList<string>? logLines, CancellationToken ct)
    {
        var trimmed = RequireActor(actor);
        DateTime? leaseExpiresAt;
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            // Recheck ownership and persist the failure log in one write transaction so a
            // late report cannot overwrite a newer holder's LastWorkerLog.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct)
                ?? throw new TaskNotFoundException(taskId);
            if (!ClaimPolicy.IsSameActor(task.ClaimedBy, trimmed))
            {
                await tx.RollbackAsync(ct);
                throw new TaskClaimConflictException(taskId, task.ClaimedBy ?? "", task.ClaimedAt);
            }

            var log = LastLines(logLines);
            if (log != null)
            {
                task.LastWorkerLog = log;
                await db.SaveChangesWithAuditAsync(trimmed, ct);
            }

            leaseExpiresAt = task.LeaseExpiresAt;
            await tx.CommitAsync(ct);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        if (leaseExpiresAt is DateTime expiry && expiry > now)
            return await HeartbeatAsync(taskId, trimmed, logLines, ct);
        return await ReadAsync(taskId, ct);
    }

    public async Task<WorkerLeaseState> UnblockAsync(int taskId, string actor, CancellationToken ct)
    {
        var trimmed = RequireActor(actor);
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        if (!task.WorkerBlocked)
            return await ReadAsync(taskId, ct);

        task.WorkerBlocked = false;
        task.StallRetryCount = 0;
        task.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesWithAuditAsync(trimmed, ct);
        await tasks.AddCommentAsync(taskId,
            $"Worker block cleared by {trimmed}. Stall retry count reset.",
            trimmed, CommentType.Note, trimmed, ct);
        return await ReadAsync(taskId, ct);
    }

    public async Task<WorkerLeaseState> ReleaseAsync(int taskId, string actor, CancellationToken ct)
    {
        var trimmed = RequireActor(actor);
        // TaskService.ReleaseAsync already clears LeaseExpiresAt in the same atomic
        // update as the claim. A second write here can wipe a newer worker's lease.
        await tasks.ReleaseAsync(taskId, trimmed, ct);
        return await ReadAsync(taskId, ct);
    }

    public async Task<int> SweepExpiredAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await using var db = await factory.CreateDbContextAsync(ct);
        var expired = await db.Tasks
            .Where(t => t.LeaseExpiresAt != null && t.LeaseExpiresAt < now && t.ClaimedBy != null)
            .Select(t => t.Id)
            .ToListAsync(ct);

        var recovered = 0;
        foreach (var id in expired)
        {
            ct.ThrowIfCancellationRequested();
            if (await RecoverAsync(id, now, ct))
                recovered++;
        }
        return recovered;
    }

    private async Task<bool> RecoverAsync(int taskId, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // BEGIN IMMEDIATE before the re-read so a concurrent release and new claim cannot
        // land between the expiry check and the recovery write.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is null
            || task.LeaseExpiresAt is null
            || task.LeaseExpiresAt >= now
            || string.IsNullOrWhiteSpace(task.ClaimedBy))
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        var holder = task.ClaimedBy;
        var expiredAt = task.LeaseExpiresAt.Value;
        var claimedAt = task.ClaimedAt;
        var logs = task.LastWorkerLog;
        var retries = task.StallRetryCount + 1;

        // Re-read the persisted row under the write lock and recover only while the same
        // expired lease and holder are still present.
        var current = await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.ClaimedBy, t.ClaimedAt, t.LeaseExpiresAt })
            .FirstOrDefaultAsync(ct);
        if (current is null
            || current.LeaseExpiresAt is null
            || current.LeaseExpiresAt >= now
            || current.LeaseExpiresAt != expiredAt
            || current.ClaimedAt != claimedAt
            || !string.Equals(current.ClaimedBy, holder, StringComparison.Ordinal))
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        // Finished or otherwise non-InProgress work is not a stall. Drop the leftover
        // expiry so the sweeper stops selecting the card, and leave the claim alone.
        if (task.Status != WorkStatus.InProgress)
        {
            task.LeaseExpiresAt = null;
            task.UpdatedAt = now;
            await db.SaveChangesWithAuditAsync("lease-sweeper", ct);
            await tx.CommitAsync(ct);
            return true;
        }

        task.StallRetryCount = retries;
        task.LeaseExpiresAt = null;
        task.ClaimedBy = null;
        task.ClaimedAt = null;
        task.UpdatedAt = now;
        if (retries > options.MaxStallRetries)
        {
            task.WorkerBlocked = true;
            if (task.Status == WorkStatus.InProgress)
                task.Status = WorkStatus.Todo;
        }
        else if (task.Status == WorkStatus.InProgress)
        {
            task.Status = WorkStatus.Todo;
        }

        await db.SaveChangesWithAuditAsync("lease-sweeper", ct);

        if (retries > options.MaxStallRetries)
        {
            var body = "Worker lease expired after repeated stalls.";
            if (!string.IsNullOrWhiteSpace(logs))
                body += "\n\nLast worker log:\n" + logs;
            await TaskService.AddCommentInContextAsync(db, taskId, body, "lease-sweeper", CommentType.Blocked, "lease-sweeper", ct);
        }
        else
        {
            await TaskService.AddCommentInContextAsync(db, taskId,
                $"Worker lease held by {holder} expired. Returned to Todo (retry {retries} of {options.MaxStallRetries}).",
                "lease-sweeper", CommentType.Note, "lease-sweeper", ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<bool> StartAndPersistLeaseAsync(
        int taskId, string actor, DateTime? expectedClaimedAt, DateTime now, IReadOnlyList<string>? logLines, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // Re-check the holder and status inside a write transaction. ClaimAsync and this
        // start/lease write are separate saves, so an operator can move the card in between.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        if (!ClaimPolicy.IsSameActor(task.ClaimedBy, actor) || task.ClaimedAt != expectedClaimedAt)
        {
            await tx.RollbackAsync(ct);
            throw new TaskClaimConflictException(taskId, task.ClaimedBy ?? "", task.ClaimedAt);
        }

        if (task.WorkerBlocked)
        {
            await tx.RollbackAsync(ct);
            throw new ValidationException($"Task {taskId} is blocked after repeated stalls.");
        }

        if (task.Status is not (WorkStatus.Todo or WorkStatus.Backlog or WorkStatus.InProgress))
        {
            await tx.RollbackAsync(ct);
            throw new ValidationException("Only Ready or Todo cards can be leased.");
        }

        var startedHere = task.Status is WorkStatus.Todo or WorkStatus.Backlog;
        if (startedHere)
            await TaskService.StartClaimedWorkerAsync(db, task, ct);

        task = await db.Tasks.FirstAsync(t => t.Id == taskId, ct);
        if (task.Status != WorkStatus.InProgress
            || task.WorkerBlocked
            || !ClaimPolicy.IsSameActor(task.ClaimedBy, actor)
            || task.ClaimedAt != expectedClaimedAt)
        {
            await tx.RollbackAsync(ct);
            throw new ValidationException("Only Ready or Todo cards can be leased.");
        }

        task.LeaseExpiresAt = now + options.LeaseTtl;
        task.ClaimedAt = now;
        var log = LastLines(logLines);
        if (log != null) task.LastWorkerLog = log;
        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
        return startedHere;
    }

    private async Task RenewLeaseAsync(int taskId, string actor, DateTime now, IReadOnlyList<string>? logLines, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await db.Tasks.Include(t => t.Feature).FirstOrDefaultAsync(t => t.Id == taskId, ct)
            ?? throw new TaskNotFoundException(taskId);
        if (!ClaimPolicy.IsSameActor(task.ClaimedBy, actor) || task.LeaseExpiresAt is null)
            throw new TaskClaimConflictException(taskId, task.ClaimedBy ?? "", task.ClaimedAt);
        if (task.LeaseExpiresAt <= now)
            throw new ValidationException($"Lease on task {taskId} has expired.");
        if (task.Feature is null)
            throw new InvalidOperationException($"Task {taskId} has no feature; cannot resolve project for audit.");

        var before = TaskService.TaskActivitySnapshot(task);
        task.ClaimedAt = now;
        task.LeaseExpiresAt = now + options.LeaseTtl;
        var log = LastLines(logLines);
        if (log != null) task.LastWorkerLog = log;
        db.ActivityEvents.Add(new ActivityEvent
        {
            ProjectId = task.Feature.ProjectId,
            EntityType = "Task",
            EntityId = task.Id,
            TaskId = task.Id,
            Actor = actor,
            EventType = "TaskClaimHeartbeat",
            BeforeJson = JsonSerializer.Serialize(before, TaskService.ActivityJsonOptions),
            AfterJson = JsonSerializer.Serialize(TaskService.TaskActivitySnapshot(task), TaskService.ActivityJsonOptions),
            Message = $"Task '{task.Name}' worker lease heartbeat by {actor}",
            CreatedAt = now
        });
        await db.SaveChangesWithAuditAsync(actor, ct);
        await tx.CommitAsync(ct);
    }

    private async Task<WorkerLeaseState> ReadAsync(int taskId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking().FirstAsync(t => t.Id == taskId, ct);
        return new WorkerLeaseState(task.Id, task.ClaimedBy, task.ClaimedAt, task.LeaseExpiresAt,
            task.StallRetryCount, task.WorkerBlocked, task.Status.ToString(), task.LastWorkerLog);
    }

    private async Task RollbackAcquireAsync(
        int taskId,
        string actor,
        DateTime? expectedClaimedAt,
        WorkStatus previousStatus,
        string? previousClaimedBy,
        DateTime? previousClaimedAt,
        DateTime? previousLeaseExpiresAt,
        string? previousAssignee,
        string? claimedAssignee,
        bool claimChangedAssignee,
        bool committedStatusTransition,
        CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
            if (task is null)
            {
                await tx.RollbackAsync(ct);
                return;
            }
            // A later holder, or a later acquire by the same actor, must keep its claim and lease.
            // Matching the actor alone would let a delayed failure undo a newer successful acquire.
            // ClaimedAt is this acquire's generation token: AssignAsync(claim: false) and status
            // edits leave it unchanged, while a later claim, release, or lease write does not.
            if (!ClaimPolicy.IsSameActor(task.ClaimedBy, actor)
                || task.ClaimedAt != expectedClaimedAt
                || task.LeaseExpiresAt is not null)
            {
                await tx.RollbackAsync(ct);
                return;
            }
            // Start and lease persistence share one transaction. If this acquire never
            // committed that start, leave Status alone so an operator move to InProgress stays.
            if (committedStatusTransition
                && previousStatus is WorkStatus.Todo or WorkStatus.Backlog
                && task.Status == WorkStatus.InProgress)
                task.Status = previousStatus;
            if (string.IsNullOrWhiteSpace(previousClaimedBy))
            {
                task.ClaimedBy = null;
                task.ClaimedAt = null;
                task.LeaseExpiresAt = null;
            }
            else
            {
                // Takeover of a stale claim must put the previous holder, timestamp and lease back.
                // Leaving the new worker in place would keep a fresh 24-hour claim with no lease.
                task.ClaimedBy = previousClaimedBy;
                task.ClaimedAt = previousClaimedAt;
                task.LeaseExpiresAt = previousLeaseExpiresAt;
            }
            // Restore Assignee only when this claim wrote it and the card still holds that value.
            // An operator reassignment after ClaimAsync must stay in place.
            if (claimChangedAssignee
                && string.Equals(task.Assignee, claimedAssignee, StringComparison.Ordinal))
                task.Assignee = previousAssignee;
            task.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesWithAuditAsync(actor, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            // The original failure is rethrown by the caller. A rollback miss is visible as a leftover claim.
        }
    }

    internal static string? LastLines(IReadOnlyList<string>? lines)
    {
        if (lines is null || lines.Count == 0) return null;
        // Keep the last 30 lines intact. Audits record a digest instead of copying
        // the body, so the retained evidence can stay complete for Blocked comments.
        var kept = lines.Where(l => l != null).TakeLast(30).ToArray();
        return kept.Length == 0 ? null : string.Join('\n', kept);
    }

    private static string RequireActor(string? actor)
    {
        var trimmed = actor?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ValidationException("Actor is required.");
        if (trimmed.Length > 200)
            throw new ValidationException("Actor must be at most 200 characters.");
        return trimmed;
    }
}

public sealed class WorkerLeaseSweeperHostedService(
    IServiceScopeFactory scopeFactory,
    FleetWorkerOptions options,
    ILogger<WorkerLeaseSweeperHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.LeaseSweeperEnabled)
        {
            logger.LogInformation("[fleet] Lease sweeper disabled.");
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(options.LeaseSweepInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var leases = scope.ServiceProvider.GetRequiredService<WorkerLeaseService>();
                    var recovered = await leases.SweepExpiredAsync(stoppingToken).ConfigureAwait(false);
                    if (recovered > 0)
                        logger.LogInformation("[fleet] Recovered {Count} expired worker leases.", recovered);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[fleet] Lease sweep failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
