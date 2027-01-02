using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow.Services;

public sealed record FleetWorkQueueTarget(
    string? MachineId, string? Engine, string? LaneId, string? Stage = null, string? Role = null);

public sealed record FleetWorkQueueItemView(
    int Id, int ProjectId, int TaskId, int Position, string QueuedBy, DateTime QueuedAt,
    string? TargetMachineId, string? TargetEngine, string? TargetLaneId, string Status,
    string? DispatchedMachineId, string? DispatchedLaneId, int? DispatchedLeaseId, DateTime? DispatchedAt,
    string? TaskName, string Stage, string Role, int? HandoffId);

public sealed record FleetWorkQueueView(
    int ProjectId, bool QueueOnly, IReadOnlyList<FleetWorkQueueItemView> Items,
    int QueuedCount, int DispatchedCount,
    int MaxInReview, int InReviewCount, bool BuildCapped,
    bool CapEstimateGitHubUnavailable = false,
    int AssignedMachineCount = 0, string? DispatchReason = null, string? DispatchReasonText = null,
    string? DefaultRepository = null, string DefaultBranch = "master", bool MergedIsEnough = false);

public sealed record FleetWorkQueueTakeResult(FleetWorkQueueItem? Item, bool BuildCapped, bool DiskLow = false);

public sealed record FleetWorkQueueAddRequest(
    IReadOnlyList<int>? TaskIds, int? TaskId, string? QueuedBy, FleetWorkQueueTarget? Target,
    string? MachineId, string? Engine, string? LaneId,
    string? Stage = null, string? Role = null, int? HandoffId = null);

/// <summary>
/// Persists each project's ordered Fleet work queue. Active rows are unique per card.
/// </summary>
public sealed class FleetWorkQueueStore(
    IDbContextFactory<AppDbContext> factory, TimeProvider clock, FleetAssignmentStore assignments,
    FleetHeartbeatStore heartbeats, IServiceProvider services)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private FleetCardEventStore? Events => services?.GetService<FleetCardEventStore>();

    public async Task<FleetWorkQueueView> GetAsync(int projectId, CancellationToken ct = default)
    {
        await ReconcileProjectAsync(projectId, ct).ConfigureAwait(false);
        await using var db = await factory.CreateDbContextAsync(ct);
        var project = await RequireProjectAsync(db, projectId, ct);
        var items = await LoadActiveAsync(db, projectId, ct);
        var review = await CountInReviewAsync(db, project, ct);
        var assigned = (await assignments.ListAsync(projectId, ct: ct)).Where(a => a.Enabled).ToArray();
        var view = ToView(project, items, review.Count, review.Estimate, assigned.Length);
        if (view.QueuedCount == 0 || assigned.Length == 0) return view;

        // The cap only pauses Build. Review, QA and Deploy can still be waiting for a worker.
        var waiting = items.Where(item => item.Status == FleetWorkQueueStatuses.Queued
            && !(view.BuildCapped && IsBuildStage(item.Stage))).ToArray();
        if (waiting.Length == 0) return view;

        var reason = await WorkerWaitReasonAsync(db, projectId, assigned, waiting, ct);
        if (reason is { } why)
            return view with { DispatchReason = why.Code, DispatchReasonText = why.Text };
        if (view.BuildCapped) return view;
        var first = waiting[0];
        var decision = (await FleetDecision.ReadAsync(db, services?.GetService<GitHubReadCache>(), ct, first.TaskId))
            .GetValueOrDefault(first.TaskId);
        if (decision?.StuckReason is { } stuck)
            return view with { DispatchReasonText = $"Card #{first.TaskId} is stuck. {stuck}" };
        if (decision?.Attention is { } attention)
            return view with { DispatchReasonText = $"Card #{first.TaskId} · {attention}" };
        return view with { DispatchReasonText = FleetQueueReasons.WaitingForRunner(first) };
    }

    private async Task<(string Code, string Text)?> WorkerWaitReasonAsync(
        AppDbContext db, int projectId, FleetAssignment[] assigned, FleetWorkQueueItemView[] waiting, CancellationToken ct)
    {
        var anyMachine = waiting.Any(item => item.TargetMachineId == null);
        var targets = waiting.Select(item => item.TargetMachineId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = assigned.Where(a => a.MaxLanes > 0 && (anyMachine || targets.Contains(a.MachineId))).ToArray();
        // VMs can claim cards, but their power state is not a PC worker heartbeat.
        if (candidates.Any(a => a.MachineId.StartsWith("vm:", StringComparison.OrdinalIgnoreCase))) return null;

        var now = clock.GetUtcNow();
        var workers = await heartbeats.ListPresenceAsync(now, ct);
        var online = candidates.Where(a => workers.GetValueOrDefault(a.MachineId)?.Online == true).ToArray();
        if (online.Length == 0)
            return (FleetQueueReasons.NoOnlineLane, anyMachine
                ? $"No online PC has a lane for project {projectId}."
                : $"No online PC with a lane for project {projectId} matches the queued cards' target machines.");

        var ready = online.Where(a =>
        {
            var beat = workers[a.MachineId].Heartbeat;
            return !beat.DiskLow && !FleetHandoffPipelineService.IsDiskLow(beat.FreeDiskGiB);
        }).ToArray();
        if (ready.Length == 0)
            return (FleetQueueReasons.DiskLow, $"The online PCs assigned to the queued cards in project {projectId} are low on disk space.");

        var readyIds = ready.Select(a => a.MachineId).ToArray();
        var leases = await (from lease in db.FleetTaskLeases.AsNoTracking()
                            join task in db.Tasks on lease.TaskId equals task.Id
                            where lease.ExpiresAt > now.UtcDateTime && readyIds.Contains(EF.Functions.Collate(lease.MachineId, "NOCASE"))
                            select new { lease.MachineId, task.Feature.ProjectId }).ToListAsync(ct);
        var byMachine = leases.ToLookup(lease => lease.MachineId, StringComparer.OrdinalIgnoreCase);
        if (ready.All(a => byMachine[a.MachineId].Count() >= FleetAssignmentStore.MaxLaneCap
            || byMachine[a.MachineId].Count(lease => lease.ProjectId == projectId) >= a.MaxLanes))
            return (FleetQueueReasons.LanesBusy, $"All available PC lanes for project {projectId} are busy.");
        return null;
    }

    public async Task<IReadOnlyDictionary<int, FleetWorkQueueItemView>> ListActiveByTaskAsync(
        int projectId, CancellationToken ct = default)
    {
        var view = await GetAsync(projectId, ct);
        return view.Items.ToDictionary(i => i.TaskId);
    }

    public async Task<IReadOnlyList<FleetWorkQueueItemView>> ListPipelineAsync(
        int projectId, CancellationToken ct = default)
    {
        await ReconcileProjectAsync(projectId, ct).ConfigureAwait(false);
        await using var db = await factory.CreateDbContextAsync(ct);
        await RequireProjectAsync(db, projectId, ct);
        var since = clock.GetUtcNow().UtcDateTime - FleetBoardComposer.DoneWindow;
        var rows = await (
            from item in db.FleetWorkQueueItems.AsNoTracking()
            join task in db.Tasks.AsNoTracking() on item.TaskId equals task.Id
            where item.ProjectId == projectId
                && (item.Status == FleetWorkQueueStatuses.Queued
                    || item.Status == FleetWorkQueueStatuses.Dispatched
                    || (item.Status == FleetWorkQueueStatuses.Done && item.UpdatedAt >= since))
            orderby item.Status == FleetWorkQueueStatuses.Queued ? 0 : 1, item.Position, item.Id
            select new FleetWorkQueueItemView(
                item.Id, item.ProjectId, item.TaskId, item.Position, item.QueuedBy, item.QueuedAt,
                item.TargetMachineId, item.TargetEngine, item.TargetLaneId, item.Status,
                item.DispatchedMachineId, item.DispatchedLaneId, item.DispatchedLeaseId, item.DispatchedAt,
                task.Name, item.Stage, item.Role, item.HandoffId)).ToListAsync(ct);
        return rows;
    }

    public async Task<bool> IsQueueOnlyAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new KeyNotFoundException($"Project {projectId} was not found.");
        return project.FleetQueueOnly;
    }

    public async Task<FleetWorkQueueView> SetQueueOnlyAsync(int projectId, bool queueOnly, string? actor, CancellationToken ct = default) =>
        await SetSettingsAsync(projectId, queueOnly, null, actor, ct);

    public async Task<FleetWorkQueueView> SetSettingsAsync(
        int projectId, bool? queueOnly, int? maxInReview, string? actor, CancellationToken ct = default,
        string? defaultBranch = null, string? repositoryName = null, bool? mergedIsEnough = null)
    {
        if (queueOnly is null && maxInReview is null && defaultBranch is null && repositoryName is null && mergedIsEnough is null)
            throw new ValidationException("queueOnly, maxInReview, defaultBranch, repositoryName, or mergedIsEnough is required.");
        if (maxInReview is int limit && limit < 0)
            throw new ValidationException("maxInReview must be 0 or greater.");
        string? normalizedBranch = null;
        if (defaultBranch is not null)
            normalizedBranch = string.IsNullOrWhiteSpace(defaultBranch) ? null : FleetRepoResolver.NormalizeBranch(defaultBranch);
        string? normalizedRepo = null;
        if (repositoryName is not null)
            normalizedRepo = string.IsNullOrWhiteSpace(repositoryName) ? null : FleetRepoResolver.NormalizeOwnerName(repositoryName);

        await using var db = await factory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new KeyNotFoundException($"Project {projectId} was not found.");
        if (queueOnly is bool only) project.FleetQueueOnly = only;
        if (mergedIsEnough is bool merged) project.FleetMergedIsEnough = merged;
        if (maxInReview is int cap) project.FleetMaxInReview = cap;
        if (defaultBranch is not null) project.FleetDefaultBranch = normalizedBranch;
        if (repositoryName is not null) project.RepositoryName = normalizedRepo;
        project.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesWithAuditAsync(Actor(actor), ct);
        return await GetAsync(projectId, ct);
    }

    public Task<FleetWorkQueueView> AddAsync(int projectId, FleetWorkQueueAddRequest request, CancellationToken ct = default) =>
        WithGate(async () =>
        {
            await AddOnceAsync(projectId, request, ct);
            return await GetAsync(projectId, ct);
        }, ct);

    // The board reloads the pipeline once after all per-card outcomes are known.
    internal Task AddWithoutReloadAsync(int projectId, FleetWorkQueueAddRequest request, CancellationToken ct) =>
        WithGate(() => AddOnceAsync(projectId, request, ct), ct);

    public Task<FleetWorkQueueView> ReorderAsync(int projectId, IReadOnlyList<int> taskIds, string? actor, CancellationToken ct = default) =>
        WithGate(() => ReorderOnceAsync(projectId, taskIds, actor, ct), ct);

    public Task<FleetWorkQueueView> RemoveAsync(int projectId, int taskId, string? actor, CancellationToken ct = default) =>
        WithGate(() => RemoveOnceAsync(projectId, taskId, actor, ct), ct);

    public async Task<bool> IsQueuedOrDispatchedAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.FleetWorkQueueItems.AsNoTracking()
            .AnyAsync(i => i.TaskId == taskId && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched), ct);
    }

    public async Task EnsureClaimAllowedAsync(int taskId, int projectId, bool ownerAssigned, bool fromQueue, CancellationToken ct = default)
    {
        if (fromQueue || ownerAssigned) return;
        if (!await IsQueueOnlyAsync(projectId, ct)) return;
        if (await IsQueuedOrDispatchedAsync(taskId, ct)) return;
        throw new ValidationException(
            "This project is in queue-only mode. Queue the card for Fleet, or assign it explicitly as the owner, before a bot can claim it.");
    }

    public Task MarkDispatchedAsync(int taskId, string machineId, string laneId, int? leaseId, CancellationToken ct = default) =>
        WithGate(() => MarkDispatchedOnceAsync(taskId, machineId, laneId, leaseId, ct), ct);

    public Task OnLeaseReleasedAsync(int taskId, CancellationToken ct = default) =>
        WithGate(() => RequeueTopOnceAsync(taskId, ct), ct);

    /// <summary>
    /// A failed release must not requeue or finish a build that is already in Review
    /// with a packet, and it must not disturb a review-stage item for that card.
    /// </summary>
    public async Task<bool> ShouldLeaveReviewedItemAsync(int taskId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is not { Status: WorkStatus.Review }) return false;
        var item = await db.FleetWorkQueueItems.AsNoTracking().FirstOrDefaultAsync(i =>
            i.TaskId == taskId
            && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched), ct);
        if (item is null) return false;
        if (!IsBuildStage(item.Stage)
            && !string.Equals(item.Stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase))
            return false;
        return await HasCompletedPacketAsync(db, taskId, ct);
    }

    public Task OnClaimRolledBackAsync(int taskId, CancellationToken ct = default) =>
        WithGate(() => RestoreOriginalOnceAsync(taskId, ct), ct);

    public Task OnLeaseExpiredAsync(int taskId, CancellationToken ct = default) =>
        WithGate(() => RequeueTopOnceAsync(taskId, ct), ct);

    public Task RestoreStatusAfterIncompleteReleaseAsync(int taskId, CancellationToken ct = default) =>
        WithGate(() => RestoreStatusAfterIncompleteReleaseOnceAsync(taskId, ct), ct);

    public Task OnCardFinishedAsync(int taskId, CancellationToken ct = default) =>
        WithGate(() => FinishAsync(taskId, FleetWorkQueueStatuses.Done, ct), ct);

    public Task EnqueueAtTopAsync(
        int projectId, int taskId, string stage, string role, int? handoffId, string? preferredMachineId,
        string? actor, CancellationToken ct = default) =>
        WithGate(() => EnqueueAtTopOnceAsync(projectId, taskId, stage, role, handoffId, preferredMachineId, actor, ct), ct);

    public async Task<FleetWorkQueueTakeResult> TryTakeMatchingAsync(
        string machineId, string laneId, string engine, int? projectId, string? role = null,
        string? stage = null, CancellationToken ct = default)
    {
        FleetWorkQueueItem? taken = null;
        var buildCapped = false;
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ReconcileAllAsync(ct).ConfigureAwait(false);
            await using var db = await factory.CreateDbContextAsync(ct);
            var assignedProjects = await AssignedProjectIdsAsync(machineId, projectId, ct);
            var caps = await LoadBuildCapsAsync(db, assignedProjects, ct);
            var machine = await assignments.GetMachineAsync(machineId, ct);
            var assignmentRoles = new Dictionary<int, IReadOnlyList<string>>();
            var beats = (await heartbeats.ListAsync(ct)).ToDictionary(h => h.MachineName, StringComparer.OrdinalIgnoreCase);
            if (IsDiskLowMachine(machineId, beats))
                return new(null, false, DiskLow: true);

            var candidates = await db.FleetWorkQueueItems
                .Where(i => i.Status == FleetWorkQueueStatuses.Queued && assignedProjects.Contains(i.ProjectId))
                .OrderBy(i => i.Position).ThenBy(i => i.Id)
                .ToListAsync(ct);
            var pipelines = await db.FleetCardPipelines.AsNoTracking()
                .Where(p => candidates.Select(c => c.TaskId).Contains(p.TaskId))
                .ToDictionaryAsync(p => p.TaskId, ct);
            var now = clock.GetUtcNow();

            foreach (var item in PreferSameMachine(candidates, pipelines, machineId))
            {
                if (!Matches(item, machineId, laneId, engine, role, stage)) continue;
                if (pipelines.TryGetValue(item.TaskId, out var pipeline)
                    && !string.IsNullOrWhiteSpace(pipeline.PreferredMachineId)
                    && !string.Equals(pipeline.PreferredMachineId, machineId, StringComparison.OrdinalIgnoreCase)
                    && await PreferredMachineCanTakeAsync(db, item, pipeline.PreferredMachineId, beats, now, ct))
                    continue;
                var task = await db.Tasks.AsNoTracking().Include(t => t.Feature)
                    .FirstOrDefaultAsync(t => t.Id == item.TaskId, ct);
                if (task is null || task.Feature.ProjectId != item.ProjectId) continue;
                if (task.Status == WorkStatus.Done) continue;
                if (task.Status == WorkStatus.Review && IsBuildStage(item.Stage)) continue;
                if (IsBuildStage(item.Stage) && caps.GetValueOrDefault(item.ProjectId))
                {
                    buildCapped = true;
                    continue;
                }
                if (!await MachineCanRunAsync(task, machineId, machine, assignmentRoles, ct))
                    continue;

                if (!await TryDispatchAsync(db, item, machineId, laneId, task.Status, clock, ct)) continue;
                taken = item;
                break;
            }
        }
        finally
        {
            Gate.Release();
        }

        return new(taken, taken is null && buildCapped);
    }

    internal static async Task<bool> TryDispatchAsync(AppDbContext db, FleetWorkQueueItem item,
        string machineId, string laneId, WorkStatus status, TimeProvider clock, CancellationToken ct)
    {
        // Some lease writers bypass Gate. Keep the database check and dispatch under one writer lock.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.FleetWorkQueueItems.AnyAsync(i => i.Id == item.Id &&
            i.Status == FleetWorkQueueStatuses.Queued, ct)) return false;

        item.Status = FleetWorkQueueStatuses.Dispatched;
        item.DispatchedMachineId = machineId;
        item.DispatchedLaneId = laneId;
        item.DispatchedAt = clock.GetUtcNow().UtcDateTime;
        item.PreviousStatus ??= (int)status;
        item.UpdatedAt = item.DispatchedAt.Value;
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<string> ExplainMissAsync(
        string machineId, string laneId, string engine, int? projectId, string? role = null,
        string? stage = null, CancellationToken ct = default)
    {
        var assignedProjects = await AssignedProjectIdsAsync(machineId, projectId, ct);
        if (assignedProjects.Length == 0)
            return FleetQueueReasons.MachineNotAssigned;

        await using var db = await factory.CreateDbContextAsync(ct);
        var queued = await db.FleetWorkQueueItems.AsNoTracking()
            .Where(i => i.Status == FleetWorkQueueStatuses.Queued && assignedProjects.Contains(i.ProjectId))
            .ToListAsync(ct);
        if (queued.Count == 0)
            return FleetQueueReasons.QueueEmpty;

        var caps = await LoadBuildCapsAsync(db, assignedProjects, ct);
        var wantedRole = string.IsNullOrWhiteSpace(role) ? FleetWorkQueueRoles.Dev : role;
        var engineMatch = false;
        var roleMatch = false;
        var buildCapped = false;
        foreach (var item in queued)
        {
            var engineOk = string.IsNullOrWhiteSpace(item.TargetEngine)
                || string.Equals(item.TargetEngine, engine, StringComparison.OrdinalIgnoreCase);
            var roleOk = string.Equals(item.Role, wantedRole, StringComparison.OrdinalIgnoreCase);
            if (engineOk) engineMatch = true;
            if (engineOk && roleOk) roleMatch = true;
            if (engineOk && roleOk
                && Matches(item, machineId, laneId, engine, role, stage)
                && IsBuildStage(item.Stage)
                && caps.GetValueOrDefault(item.ProjectId))
                buildCapped = true;
        }

        if (buildCapped)
            return FleetQueueReasons.BuildCapped;
        if (!engineMatch)
            return FleetQueueReasons.EngineMismatch;
        if (!roleMatch)
            return FleetQueueReasons.RoleMismatch;
        return FleetQueueReasons.NoMatch;
    }

    public Task RevertDispatchAsync(int itemId, string machineId, string laneId, CancellationToken ct = default) =>
        WithGate(() => RevertDispatchOnceAsync(itemId, machineId, laneId, ct), ct);

    internal Action<int>? OnReconcileProject { get; set; }

    public async Task ReconcileProjectAsync(int projectId, CancellationToken ct = default)
    {
        OnReconcileProject?.Invoke(projectId);
        await using var db = await factory.CreateDbContextAsync(ct);
        await ReconcileAsync(db, projectId, ct);
    }

    private async Task ReconcileAllAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var projectIds = await db.FleetWorkQueueItems.AsNoTracking()
            .Where(i => i.Status == FleetWorkQueueStatuses.Dispatched || i.Status == FleetWorkQueueStatuses.Queued)
            .Select(i => i.ProjectId)
            .Distinct()
            .ToListAsync(ct);
        foreach (var projectId in projectIds)
            await ReconcileAsync(db, projectId, ct);
    }

    private async Task ReconcileAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var active = await db.FleetWorkQueueItems
            .Where(i => i.ProjectId == projectId
                && (i.Status == FleetWorkQueueStatuses.Dispatched || i.Status == FleetWorkQueueStatuses.Queued))
            .ToListAsync(ct);
        if (active.Count == 0) return;

        var taskIds = active.Select(i => i.TaskId).ToArray();
        var tasks = await db.Tasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
        var leases = await db.FleetTaskLeases.AsNoTracking().Where(l => taskIds.Contains(l.TaskId)).ToDictionaryAsync(l => l.TaskId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var changed = false;

        foreach (var item in active)
        {
            tasks.TryGetValue(item.TaskId, out var task);
            if (task is null || task.Status == WorkStatus.Done)
            {
                Mark(item, FleetWorkQueueStatuses.Done, now);
                changed = true;
                continue;
            }

            // A failed release leaves a Review card that already has a packet.
            // Do not finish or requeue that build, and do not move a review-stage item.
            if (task.Status == WorkStatus.Review
                && await ShouldLeaveReleasedReviewItemAsync(db, item, leases, now, ct))
                continue;

            if (task.Status == WorkStatus.Review && IsBuildStage(item.Stage))
            {
                Mark(item, FleetWorkQueueStatuses.Done, now);
                changed = true;
                continue;
            }

            if (item.Status != FleetWorkQueueStatuses.Dispatched) continue;

            leases.TryGetValue(item.TaskId, out var lease);
            if (lease != null && lease.ExpiresAt > now) continue;
            // next() marks the item dispatched before assign creates the lease. A concurrent
            // take or GET must not treat that in-flight window as an abandoned dispatch.
            if (lease is null && IsInFlightDispatch(item, now)) continue;

            // An expired lease that has not been archived yet is this dispatch's expiry.
            // Do not consult older released history for the same card.
            if (lease != null && lease.ExpiresAt <= now
                && (item.DispatchedLeaseId is null || lease.Id == item.DispatchedLeaseId))
            {
                await RequeueTopTrackedAsync(db, item, now, ct);
                changed = true;
                continue;
            }

            var history = await HistoryForDispatchAsync(db, item, ct);
            if (history is { EndReason: "released" })
            {
                // A release without a completed stage handoff is a retry, not Done.
                await RequeueTopTrackedAsync(db, item, now, ct);
                changed = true;
            }
            else if (history is { EndReason: "transferred" })
            {
                // The previous holder was released so the owner could move the card.
                // Keep the item dispatched until the replacement lease is recorded.
                if (history.EndedAt > now.AddSeconds(-30)) continue;
                await RequeueTopTrackedAsync(db, item, now, ct);
                changed = true;
            }
            else
            {
                await RequeueTopTrackedAsync(db, item, now, ct);
                changed = true;
            }
        }

        if (changed)
            await db.SaveChangesWithAuditAsync("fleet-queue-reconcile", ct);
    }

    private async Task AddOnceAsync(int projectId, FleetWorkQueueAddRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ids = (request.TaskIds ?? [])
            .Concat(request.TaskId is int single ? [single] : Array.Empty<int>())
            .Where(id => id > 0)
            .Distinct()
            .ToArray();
        if (ids.Length == 0)
            throw new ValidationException("taskIds is required.");

        var target = NormalizeTarget(request);
        string stage;
        string role;
        try
        {
            stage = FleetWorkQueueStages.Normalize(request.Stage ?? request.Target?.Stage);
            role = FleetWorkQueueRoles.Normalize(request.Role ?? request.Target?.Role);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new ValidationException(ex.Message);
        }
        var actor = Actor(request.QueuedBy);

        await using var db = await factory.CreateDbContextAsync(ct);
        var added = await TrackAddAsync(db, projectId, ids, target, stage, role, actor, request.HandoffId, ct);
        await db.SaveChangesWithAuditAsync(actor, ct);
        if (Events != null)
        {
            foreach (var taskId in added)
            {
                await Events.TryRecordAsync(taskId, FleetCardEventKinds.Queued, actor,
                    $"Queued for {stage} ({role}).", target.MachineId, target.LaneId, stage, ct);
                var brief = await db.FleetCardBriefs.AsNoTracking().FirstOrDefaultAsync(b => b.TaskId == taskId, ct);
                if (brief != null)
                    await Events.SyncChecklistFromBriefAsync(taskId, brief.DoneWhen, ct);
            }
        }
    }

    internal async Task<List<int>> TrackAddAsync(AppDbContext db, int projectId, int[] ids,
        FleetWorkQueueTarget target, string stage, string role, string actor, int? handoffId, CancellationToken ct)
    {
        await RequireProjectAsync(db, projectId, ct);
        var tasks = await db.Tasks.AsNoTracking().Include(t => t.Feature)
            .Where(t => ids.Contains(t.Id))
            .ToListAsync(ct);
        if (tasks.Count != ids.Length)
            throw new ValidationException("Every queued card must exist.");
        if (tasks.Any(t => t.Feature.ProjectId != projectId))
            throw new ValidationException("Every queued card must belong to this project.");
        if (string.Equals(stage, FleetWorkQueueStages.Build, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var taskId in ids)
            {
                var brief = await db.FleetCardBriefs.AsNoTracking().FirstOrDefaultAsync(b => b.TaskId == taskId, ct);
                if (brief is null
                    || string.IsNullOrWhiteSpace(brief.Goal)
                    || string.IsNullOrWhiteSpace(brief.FilesToTouch)
                    || string.IsNullOrWhiteSpace(brief.TestPlan)
                    || string.IsNullOrWhiteSpace(brief.DoneWhen))
                    throw new ValidationException(
                        $"Card {taskId} needs a brief before it can be queued for build: goal, files to touch, test, and done-when.");
            }
        }

        var existing = await db.FleetWorkQueueItems
            .Where(i => i.ProjectId == projectId && ids.Contains(i.TaskId)
                && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched))
            .Select(i => i.TaskId)
            .ToListAsync(ct);
        var skip = existing.ToHashSet();
        var added = new List<int>();
        var nextPosition = await NextPositionAsync(db, projectId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var taskId in ids)
        {
            if (!skip.Add(taskId)) continue;
            added.Add(taskId);
            var queuedTask = tasks.First(t => t.Id == taskId);
            db.FleetWorkQueueItems.Add(new FleetWorkQueueItem
            {
                ProjectId = projectId,
                TaskId = taskId,
                Position = nextPosition++,
                QueuedBy = actor,
                QueuedAt = now,
                TargetMachineId = target.MachineId,
                TargetEngine = target.Engine,
                TargetLaneId = target.LaneId,
                Stage = stage,
                Role = role,
                HandoffId = handoffId,
                Status = FleetWorkQueueStatuses.Queued,
                PreviousStatus = (int)queuedTask.Status,
                UpdatedAt = now
            });
            var pipeline = await db.FleetCardPipelines.FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
            if (pipeline is null)
            {
                db.FleetCardPipelines.Add(new FleetCardPipeline
                {
                    TaskId = taskId,
                    ProjectId = projectId,
                    Stage = stage,
                    PreferredMachineId = target.MachineId,
                    UpdatedAt = now
                });
            }
            else
            {
                pipeline.Stage = stage;
                pipeline.UpdatedAt = now;
            }
        }

        return added;
    }

    private async Task<FleetWorkQueueView> EnqueueAtTopOnceAsync(
        int projectId, int taskId, string stage, string role, int? handoffId, string? preferredMachineId,
        string? actor, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await TrackEnqueueAtTopAsync(db, projectId, taskId, stage, role, handoffId, preferredMachineId, actor, ct);
        await db.SaveChangesWithAuditAsync(Actor(actor), ct);
        return await GetAsync(projectId, ct);
    }

    // Keep the completed dispatch and its successor in the same SQLite transaction as
    // the pipeline stage. A process exit cannot leave a stage without its queue item.
    internal Task SaveStageAndEnqueueAsync(AppDbContext db, FleetCardPipeline pipeline, string actor, CancellationToken ct)
    {
        // A runner's DELETE already owns the SQLite writer. Never wait on Gate under that lock.
        if (db.Database.CurrentTransaction != null)
            return SaveHandoffAsync();

        return WithGate(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await SaveHandoffAsync();
            await tx.CommitAsync(ct);
        }, ct);

        async Task SaveHandoffAsync()
        {
            var original = db.Entry(pipeline).OriginalValues.GetValue<string>(nameof(pipeline.Stage));
            var persisted = await db.FleetCardPipelines.AsNoTracking().Where(p => p.TaskId == pipeline.TaskId)
                .Select(p => p.Stage).SingleAsync(ct);
            if (original != persisted)
                throw new ValidationException("The pipeline stage changed before this handoff could be applied.");
            var now = clock.GetUtcNow().UtcDateTime;
            if (original == FleetWorkQueueStages.Build && pipeline.Stage == FleetWorkQueueStages.Review)
                await TaskService.ChangeStatusInContextAsync(db, pipeline.TaskId, WorkStatus.Review, actor, ct, verifyLeaseAt: now);
            if (pipeline.Stage == FleetWorkQueueStages.Build &&
                await db.Tasks.AnyAsync(t => t.Id == pipeline.TaskId && (t.Status == WorkStatus.Review || t.Status == WorkStatus.Done), ct))
                await TaskService.ChangeStatusInContextAsync(db, pipeline.TaskId, WorkStatus.InProgress, actor, ct, verifyLeaseAt: now);
            await FleetLeaseStore.ReleaseForHandoffAsync(db, pipeline.TaskId, now, ct);
            var active = await db.FleetWorkQueueItems.Where(i => i.TaskId == pipeline.TaskId
                && (i.Status == FleetWorkQueueStatuses.Dispatched || i.Status == FleetWorkQueueStatuses.Queued)).ToListAsync(ct);
            foreach (var item in active) Mark(item, FleetWorkQueueStatuses.Done, clock.GetUtcNow().UtcDateTime);
            await db.SaveChangesWithAuditAsync(actor, ct);
            await TrackEnqueueAtTopAsync(db, pipeline.ProjectId, pipeline.TaskId, pipeline.Stage, FleetPipelineStages.RoleFor(pipeline.Stage),
                pipeline.LastHandoffId, pipeline.PreferredMachineId, actor, ct);
            await db.SaveChangesWithAuditAsync(actor, ct);
        }
    }

    private Task TrackEnqueueAtTopAsync(AppDbContext db,
        int projectId, int taskId, string stage, string role, int? handoffId, string? preferredMachineId,
        string? actor, CancellationToken ct) =>
        TrackEnqueueAtTopAsync(db, projectId, taskId, stage, role, handoffId, preferredMachineId, actor, ct,
            clock.GetUtcNow().UtcDateTime, Events != null);

    internal static async Task TrackEnqueueAtTopAsync(AppDbContext db,
        int projectId, int taskId, string stage, string role, int? handoffId, string? preferredMachineId,
        string? actor, CancellationToken ct, DateTime now, bool recordEvent, WorkStatus? reopeningStatus = null)
    {
        string normalizedStage;
        string normalizedRole;
        try
        {
            normalizedStage = FleetWorkQueueStages.Normalize(stage);
            normalizedRole = FleetWorkQueueRoles.Normalize(role);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new ValidationException(ex.Message);
        }

        await RequireProjectAsync(db, projectId, ct);
        var existing = await db.FleetWorkQueueItems.FirstOrDefaultAsync(i =>
            i.ProjectId == projectId && i.TaskId == taskId
            && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched), ct);
        var pipeline = await db.FleetCardPipelines.FirstOrDefaultAsync(p => p.TaskId == taskId, ct);
        if (pipeline != null && !string.IsNullOrWhiteSpace(preferredMachineId))
            pipeline.PreferredMachineId = preferredMachineId;
        var currentStatus = (int?)reopeningStatus ?? await db.Tasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => (int?)t.Status)
            .FirstOrDefaultAsync(ct);
        if (existing != null)
        {
            existing.Status = FleetWorkQueueStatuses.Queued;
            existing.Stage = normalizedStage;
            existing.Role = normalizedRole;
            existing.HandoffId = handoffId ?? existing.HandoffId;
            existing.Position = 1;
            existing.DispatchedMachineId = null;
            existing.DispatchedLaneId = null;
            existing.DispatchedLeaseId = null;
            existing.DispatchedAt = null;
            if (currentStatus is int value && value != (int)WorkStatus.InProgress)
                existing.PreviousStatus = value;
            else
                existing.PreviousStatus ??= currentStatus;
            existing.UpdatedAt = now;
        }
        else
        {
            db.FleetWorkQueueItems.Add(new FleetWorkQueueItem
            {
                ProjectId = projectId,
                TaskId = taskId,
                Position = 1,
                QueuedBy = Actor(actor),
                QueuedAt = now,
                TargetMachineId = null,
                Stage = normalizedStage,
                Role = normalizedRole,
                HandoffId = handoffId,
                Status = FleetWorkQueueStatuses.Queued,
                PreviousStatus = currentStatus == (int)WorkStatus.InProgress ? (int)WorkStatus.Todo : currentStatus,
                UpdatedAt = now
            });
        }

        var queued = await db.FleetWorkQueueItems
            .Where(i => i.ProjectId == projectId && i.Status == FleetWorkQueueStatuses.Queued && i.TaskId != taskId)
            .OrderBy(i => i.Position).ThenBy(i => i.Id)
            .ToListAsync(ct);
        var position = 2;
        foreach (var row in queued)
        {
            row.Position = position++;
            row.UpdatedAt = now;
        }

        if (recordEvent)
            db.FleetCardEvents.Add(new FleetCardEvent
            {
                TaskId = taskId, Kind = FleetCardEventKinds.Requeued, Actor = Actor(actor), MachineId = preferredMachineId,
                Message = $"Requeued for {normalizedStage} ({normalizedRole}).", Detail = normalizedStage, CreatedAt = now
            });
    }

    private async Task<FleetWorkQueueView> ReorderOnceAsync(
        int projectId, IReadOnlyList<int> taskIds, string? actor, CancellationToken ct)
    {
        if (taskIds is null || taskIds.Count == 0)
            throw new ValidationException("taskIds is required.");
        await using var db = await factory.CreateDbContextAsync(ct);
        await RequireProjectAsync(db, projectId, ct);
        var queued = await db.FleetWorkQueueItems
            .Where(i => i.ProjectId == projectId && i.Status == FleetWorkQueueStatuses.Queued)
            .ToListAsync(ct);
        var byTask = queued.ToDictionary(i => i.TaskId);
        var ordered = queued.OrderBy(i => i.Position).ThenBy(i => i.Id).ToList();
        var supplied = new List<FleetWorkQueueItem>();
        var seen = new HashSet<int>();
        foreach (var taskId in taskIds)
        {
            if (!byTask.TryGetValue(taskId, out var item) || !seen.Add(taskId)) continue;
            supplied.Add(item);
        }
        // A build-only reorder names a subset. Put that permutation back into the
        // slots those cards already occupy so review, QA, and deploy items keep their place.
        var slots = ordered
            .Select((item, index) => (item, index))
            .Where(pair => seen.Contains(pair.item.TaskId))
            .Select(pair => pair.index)
            .ToList();
        for (var i = 0; i < slots.Count && i < supplied.Count; i++)
            ordered[slots[i]] = supplied[i];
        var now = clock.GetUtcNow().UtcDateTime;
        var position = 1;
        foreach (var item in ordered)
        {
            item.Position = position++;
            item.UpdatedAt = now;
        }
        await db.SaveChangesWithAuditAsync(Actor(actor), ct);
        return await GetAsync(projectId, ct);
    }

    private async Task<FleetWorkQueueView> RemoveOnceAsync(int projectId, int taskId, string? actor, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await RequireProjectAsync(db, projectId, ct);
        var item = await db.FleetWorkQueueItems.FirstOrDefaultAsync(i =>
            i.ProjectId == projectId && i.TaskId == taskId
            && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched), ct);
        if (item is null)
            throw new KeyNotFoundException($"Card {taskId} is not in this project's Fleet queue.");
        Mark(item, FleetWorkQueueStatuses.Removed, clock.GetUtcNow().UtcDateTime);
        await CompactQueuedAsync(db, projectId, ct);
        await db.SaveChangesWithAuditAsync(Actor(actor), ct);
        return await GetAsync(projectId, ct);
    }

    private async Task MarkDispatchedOnceAsync(int taskId, string machineId, string laneId, int? leaseId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var item = await db.FleetWorkQueueItems.FirstOrDefaultAsync(i =>
            i.TaskId == taskId && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched), ct);
        if (item is null) return;
        var now = clock.GetUtcNow().UtcDateTime;
        var claimed = item.Status != FleetWorkQueueStatuses.Dispatched
            || !string.Equals(item.DispatchedLaneId, laneId, StringComparison.OrdinalIgnoreCase);
        item.Status = FleetWorkQueueStatuses.Dispatched;
        item.DispatchedMachineId = machineId;
        item.DispatchedLaneId = laneId;
        item.DispatchedLeaseId = leaseId;
        item.DispatchedAt ??= now;
        if (item.PreviousStatus is null)
        {
            var status = await db.Tasks.AsNoTracking()
                .Where(t => t.Id == taskId)
                .Select(t => (int?)t.Status)
                .FirstOrDefaultAsync(ct);
            // Claim may already have moved the card to In Progress. Prefer the
            // status recorded when the card was queued.
            if (status is int value && value != (int)WorkStatus.InProgress)
                item.PreviousStatus = value;
        }
        item.UpdatedAt = now;
        await db.SaveChangesWithAuditAsync($"{machineId}/{laneId}", ct);
        if (claimed && Events != null)
            await Events.TryRecordAsync(taskId, FleetCardEventKinds.Claimed, $"{machineId}/{laneId}",
                $"Claimed by {laneId} on {machineId}.", machineId, laneId, null, ct);
    }

    private async Task FinishAsync(int taskId, string status, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var items = await db.FleetWorkQueueItems
            .Where(i => i.TaskId == taskId && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched))
            .ToListAsync(ct);
        if (items.Count == 0) return;
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var item in items)
        {
            Mark(item, status, now);
            await CompactQueuedAsync(db, item.ProjectId, ct);
        }
        await db.SaveChangesWithAuditAsync("fleet-queue", ct);
    }

    private async Task RequeueTopOnceAsync(int taskId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var item = await db.FleetWorkQueueItems.FirstOrDefaultAsync(i =>
            i.TaskId == taskId && i.Status == FleetWorkQueueStatuses.Dispatched, ct);
        if (item is null) return;
        var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is { Status: WorkStatus.Done }
            || (task is { Status: WorkStatus.Review } && IsBuildStage(item.Stage)))
        {
            Mark(item, FleetWorkQueueStatuses.Done, clock.GetUtcNow().UtcDateTime);
        }
        else
        {
            await RequeueTopTrackedAsync(db, item, clock.GetUtcNow().UtcDateTime, ct);
        }
        await db.SaveChangesWithAuditAsync("fleet-queue-requeue", ct);
        if (Events != null && item.Status == FleetWorkQueueStatuses.Queued)
            await Events.TryRecordAsync(taskId, FleetCardEventKinds.Requeued, "fleet-queue-requeue",
                "Requeued after the lease ended.", item.TargetMachineId, null, item.Stage, ct);
    }

    private async Task RevertDispatchOnceAsync(int itemId, string machineId, string laneId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var item = await db.FleetWorkQueueItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null || item.Status != FleetWorkQueueStatuses.Dispatched) return;
        if (!string.Equals(item.DispatchedMachineId, machineId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(item.DispatchedLaneId, laneId, StringComparison.OrdinalIgnoreCase))
            return;
        await RestorePreviousStatusAsync(db, item, ct);
        RestoreQueuedAtOriginalPosition(item, clock.GetUtcNow().UtcDateTime);
        await db.SaveChangesWithAuditAsync("fleet-queue-revert", ct);
    }

    private async Task RestoreStatusAfterIncompleteReleaseOnceAsync(int taskId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var item = await db.FleetWorkQueueItems
            .Where(i => i.TaskId == taskId)
            .OrderByDescending(i => i.UpdatedAt).ThenByDescending(i => i.Id)
            .FirstOrDefaultAsync(ct);
        if (item is null) return;
        await RestorePreviousStatusAsync(db, item, ct);
        await db.SaveChangesWithAuditAsync("fleet-queue-requeue", ct);
    }

    private async Task RestoreOriginalOnceAsync(int taskId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var item = await db.FleetWorkQueueItems.FirstOrDefaultAsync(i =>
            i.TaskId == taskId && i.Status == FleetWorkQueueStatuses.Dispatched, ct);
        if (item is null) return;
        await RestorePreviousStatusAsync(db, item, ct);
        RestoreQueuedAtOriginalPosition(item, clock.GetUtcNow().UtcDateTime);
        await db.SaveChangesWithAuditAsync("fleet-queue-rollback", ct);
    }

    private static void RestoreQueuedAtOriginalPosition(FleetWorkQueueItem item, DateTime now)
    {
        item.Status = FleetWorkQueueStatuses.Queued;
        item.DispatchedMachineId = null;
        item.DispatchedLaneId = null;
        item.DispatchedLeaseId = null;
        item.DispatchedAt = null;
        item.UpdatedAt = now;
    }

    private static async Task<FleetTaskLeaseHistory?> HistoryForDispatchAsync(
        AppDbContext db, FleetWorkQueueItem item, CancellationToken ct)
    {
        var query = db.FleetTaskLeaseHistories.AsNoTracking().Where(h => h.TaskId == item.TaskId);
        if (item.DispatchedLeaseId is int leaseId)
        {
            var matched = await query.Where(h => h.LeaseId == leaseId)
                .OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id)
                .FirstOrDefaultAsync(ct);
            if (matched != null) return matched;
            // Rows written before LeaseId existed still belong to this dispatch when they
            // ended after it started and match the holder.
            query = query.Where(h => h.LeaseId == null);
        }
        if (item.DispatchedAt is DateTime dispatchedAt)
            query = query.Where(h => h.EndedAt >= dispatchedAt);
        if (!string.IsNullOrWhiteSpace(item.DispatchedMachineId))
            query = query.Where(h => h.MachineId == item.DispatchedMachineId);
        if (!string.IsNullOrWhiteSpace(item.DispatchedLaneId))
            query = query.Where(h => h.LaneId == item.DispatchedLaneId);
        return await query.OrderByDescending(h => h.EndedAt).ThenByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);
    }

    private async Task<bool> MachineCanRunAsync(
        TaskItem task,
        string machineId,
        FleetMachineRecord? machine,
        Dictionary<int, IReadOnlyList<string>> assignmentRoles,
        CancellationToken ct)
    {
        var card = new FleetCardRouting(
            task.Id, task.Feature.ProjectId, FleetRouting.NormalizeRole(task.AssignedRole),
            FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
            string.IsNullOrWhiteSpace(task.PreferredCli) ? null : FleetRouting.OptionalCli(task.PreferredCli));
        if (card.AssignedRole == FleetRouting.DefaultRole && card.RequiredCapabilities.Count == 0)
            return true;

        if (!assignmentRoles.TryGetValue(task.Feature.ProjectId, out var roles))
        {
            roles = (await assignments.ListAsync(task.Feature.ProjectId, machineId, ct)).FirstOrDefault()?.Roles ?? [];
            assignmentRoles[task.Feature.ProjectId] = roles;
        }

        var eligibility = FleetRouting.Evaluate(
            machineId,
            machine?.Capabilities ?? [],
            machine?.Roles ?? [FleetRouting.DefaultRole],
            roles,
            machine?.PreferredCli,
            card);
        return eligibility.Eligible;
    }

    private static async Task RequeueTopTrackedAsync(AppDbContext db, FleetWorkQueueItem item, DateTime now, CancellationToken ct)
    {
        await ReleaseExpiredHolderClaimAsync(db, item, now, ct);
        await RestorePreviousStatusAsync(db, item, ct);
        var queued = await db.FleetWorkQueueItems
            .Where(i => i.ProjectId == item.ProjectId && i.Status == FleetWorkQueueStatuses.Queued && i.Id != item.Id)
            .OrderBy(i => i.Position).ThenBy(i => i.Id)
            .ToListAsync(ct);
        item.Status = FleetWorkQueueStatuses.Queued;
        item.Position = 1;
        item.DispatchedMachineId = null;
        item.DispatchedLaneId = null;
        item.DispatchedLeaseId = null;
        item.DispatchedAt = null;
        item.UpdatedAt = now;
        var position = 2;
        foreach (var row in queued)
        {
            row.Position = position++;
            row.UpdatedAt = now;
        }
    }

    private static async Task ReleaseExpiredHolderClaimAsync(
        AppDbContext db, FleetWorkQueueItem item, DateTime now, CancellationToken ct)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == item.TaskId, ct);
        if (task is null) return;
        if (!FleetLeaseStore.IsOutgoingHolder(task.ClaimedBy, item.DispatchedMachineId, item.DispatchedLaneId))
            return;
        task.ClaimedBy = null;
        task.ClaimedAt = null;
        task.UpdatedAt = now;
    }

    internal static async Task RestorePreviousStatusAsync(
        AppDbContext db, FleetWorkQueueItem item, CancellationToken ct)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == item.TaskId, ct);
        if (task is null || task.Status is WorkStatus.Done or WorkStatus.Review)
            return;
        // In Progress recorded at queue time is the dispatch status, so a requeued
        // card with no holder returns to Todo and the board matches the Queued chip.
        var restore = item.PreviousStatus is int previous
            && Enum.IsDefined(typeof(WorkStatus), previous)
            && (WorkStatus)previous is not WorkStatus.InProgress
            ? (WorkStatus)previous
            : WorkStatus.Todo;
        if (restore is WorkStatus.Done or WorkStatus.Review)
            return;
        if (task.Status == restore)
            return;
        if (task.Status != WorkStatus.InProgress)
            return;
        // A newer lane already claimed the card. Leave its In Progress status alone.
        if (!string.IsNullOrWhiteSpace(task.ClaimedBy)
            && !FleetLeaseStore.IsOutgoingHolder(task.ClaimedBy, item.DispatchedMachineId, item.DispatchedLaneId))
            return;
        task.Status = restore;
        task.UpdatedAt = DateTime.UtcNow;
    }

    private static async Task CompactQueuedAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var queued = await db.FleetWorkQueueItems
            .Where(i => i.ProjectId == projectId && i.Status == FleetWorkQueueStatuses.Queued)
            .OrderBy(i => i.Position).ThenBy(i => i.Id)
            .ToListAsync(ct);
        var position = 1;
        foreach (var item in queued)
            item.Position = position++;
    }

    private async Task<int[]> AssignedProjectIdsAsync(string machineId, int? projectId, CancellationToken ct)
    {
        var rows = (await assignments.ListAsync(machineId: machineId, ct: ct))
            .Where(a => a.Enabled)
            .Select(a => a.ProjectId)
            .Distinct()
            .ToArray();
        if (projectId is int only)
            return rows.Contains(only) ? [only] : [];
        return rows;
    }

    private async Task<Dictionary<int, bool>> LoadBuildCapsAsync(
        AppDbContext db, int[] projectIds, CancellationToken ct)
    {
        if (projectIds.Length == 0) return [];
        var projects = await db.Projects.AsNoTracking()
            .Where(p => projectIds.Contains(p.Id))
            .ToListAsync(ct);
        var caps = new Dictionary<int, bool>();
        foreach (var project in projects)
        {
            var review = await CountInReviewAsync(db, project, ct);
            caps[project.Id] = review.Count >= project.FleetMaxInReview;
        }
        return caps;
    }

    private static bool IsInFlightDispatch(FleetWorkQueueItem item, DateTime now) =>
        item.DispatchedAt is DateTime dispatchedAt && now - dispatchedAt < TimeSpan.FromSeconds(30);

    private static bool Matches(
        FleetWorkQueueItem item, string machineId, string laneId, string engine, string? role, string? stage)
    {
        if (!string.IsNullOrWhiteSpace(item.TargetMachineId)
            && !string.Equals(item.TargetMachineId, machineId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(item.TargetLaneId)
            && !string.Equals(item.TargetLaneId, laneId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(item.TargetEngine)
            && !string.Equals(item.TargetEngine, engine, StringComparison.OrdinalIgnoreCase))
            return false;
        var wantedRole = string.IsNullOrWhiteSpace(role) ? FleetWorkQueueRoles.Dev : role;
        if (!string.Equals(item.Role, wantedRole, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(stage)
            && !string.Equals(item.Stage, stage, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool IsBuildStage(string? stage) =>
        string.IsNullOrWhiteSpace(stage)
        || string.Equals(stage, FleetWorkQueueStages.Build, StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> HasCompletedPacketAsync(AppDbContext db, int taskId, CancellationToken ct)
    {
        var packet = await db.FleetTaskHandoffs.AsNoTracking()
            .Where(h => h.TaskId == taskId && h.Packet)
            .OrderByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);
        return packet is not null && !string.IsNullOrWhiteSpace(packet.PrUrl);
    }

    private static async Task<bool> ShouldLeaveReleasedReviewItemAsync(
        AppDbContext db,
        FleetWorkQueueItem item,
        IReadOnlyDictionary<int, FleetTaskLease> leases,
        DateTime now,
        CancellationToken ct)
    {
        if (item.Status != FleetWorkQueueStatuses.Dispatched) return false;
        if (!IsBuildStage(item.Stage)
            && !string.Equals(item.Stage, FleetWorkQueueStages.Review, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!await HasCompletedPacketAsync(db, item.TaskId, ct)) return false;
        if (leases.TryGetValue(item.TaskId, out var lease) && lease.ExpiresAt > now)
            return false;
        var history = await HistoryForDispatchAsync(db, item, ct);
        return history is { EndReason: "released" };
    }

    private static IEnumerable<FleetWorkQueueItem> PreferSameMachine(
        IReadOnlyList<FleetWorkQueueItem> candidates,
        IReadOnlyDictionary<int, FleetCardPipeline> pipelines,
        string machineId) =>
        candidates
            .OrderByDescending(item =>
                pipelines.TryGetValue(item.TaskId, out var pipeline)
                && string.Equals(pipeline.PreferredMachineId, machineId, StringComparison.OrdinalIgnoreCase))
            .ThenBy(item => item.Position)
            .ThenBy(item => item.Id);

    private async Task<bool> PreferredMachineCanTakeAsync(
        AppDbContext db,
        FleetWorkQueueItem item,
        string preferredMachineId,
        IReadOnlyDictionary<string, FleetPcHeartbeat> beats,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!PreferredMachineAvailable(preferredMachineId, beats, now)) return false;
        var assigned = await AssignedProjectIdsAsync(preferredMachineId, item.ProjectId, ct);
        if (!assigned.Contains(item.ProjectId)) return false;

        var assignment = (await assignments.ListAsync(item.ProjectId, preferredMachineId, ct)).FirstOrDefault();
        if (assignment is null || !assignment.Enabled) return false;
        var machineLeases = await db.FleetTaskLeases.AsNoTracking()
            .CountAsync(l => l.MachineId == preferredMachineId && l.ExpiresAt > now.UtcDateTime, ct);
        if (machineLeases >= FleetAssignmentStore.MaxLaneCap) return false;
        var activeLeases = await (
            from lease in db.FleetTaskLeases.AsNoTracking()
            join taskRow in db.Tasks.AsNoTracking() on lease.TaskId equals taskRow.Id
            where lease.MachineId == preferredMachineId
                && lease.ExpiresAt > now.UtcDateTime
                && taskRow.Feature.ProjectId == item.ProjectId
            select lease.Id).CountAsync(ct);
        if (activeLeases >= assignment.MaxLanes) return false;

        var task = await db.Tasks.AsNoTracking().Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == item.TaskId, ct);
        if (task is null) return false;
        var machine = await assignments.GetMachineAsync(preferredMachineId, ct);
        return await MachineCanRunAsync(task, preferredMachineId, machine, new Dictionary<int, IReadOnlyList<string>>(), ct);
    }

    private bool PreferredMachineAvailable(
        string preferredMachineId, IReadOnlyDictionary<string, FleetPcHeartbeat> beats, DateTimeOffset now)
    {
        var name = preferredMachineId.Length > 3 ? preferredMachineId[3..] : preferredMachineId;
        if (!beats.TryGetValue(name, out var beat) && !beats.TryGetValue(preferredMachineId, out beat))
            return false;
        if (!heartbeats.IsFresh(beat, now)) return false;
        return !beat.DiskLow && !FleetHandoffPipelineService.IsDiskLow(beat.FreeDiskGiB);
    }

    private static bool IsDiskLowMachine(string machineId, IReadOnlyDictionary<string, FleetPcHeartbeat> beats)
    {
        var name = machineId.Length > 3 ? machineId[3..] : machineId;
        if (!beats.TryGetValue(name, out var beat) && !beats.TryGetValue(machineId, out beat))
            return false;
        return beat.DiskLow || FleetHandoffPipelineService.IsDiskLow(beat.FreeDiskGiB);
    }

    private static FleetWorkQueueTarget NormalizeTarget(FleetWorkQueueAddRequest request)
    {
        var machine = request.Target?.MachineId ?? request.MachineId;
        var engine = request.Target?.Engine ?? request.Engine;
        var lane = request.Target?.LaneId ?? request.LaneId;
        string? normalizedMachine = null;
        if (!string.IsNullOrWhiteSpace(machine))
            normalizedMachine = FleetAssignmentStore.NormalizeMachineId(machine);
        string? normalizedEngine = null;
        if (!string.IsNullOrWhiteSpace(engine))
        {
            normalizedEngine = engine.Trim().ToLowerInvariant();
            if (normalizedEngine is not ("claude" or "codex" or "agy" or "gsd"))
                throw new ValidationException("target engine must be claude, codex, agy, or gsd.");
        }
        string? normalizedLane = null;
        if (!string.IsNullOrWhiteSpace(lane))
            normalizedLane = FleetCoordination.NormalizeLaneId(lane);
        try
        {
            var stage = string.IsNullOrWhiteSpace(request.Target?.Stage) ? null : FleetWorkQueueStages.Normalize(request.Target.Stage);
            var role = FleetWorkQueueRoles.NormalizeOptional(request.Target?.Role);
            return new(normalizedMachine, normalizedEngine, normalizedLane, stage, role);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new ValidationException(ex.Message);
        }
    }

    private static async Task<Project> RequireProjectAsync(AppDbContext db, int projectId, CancellationToken ct) =>
        await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct)
        ?? throw new KeyNotFoundException($"Project {projectId} was not found.");

    private static async Task<List<FleetWorkQueueItemView>> LoadActiveAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var rows = await (
            from item in db.FleetWorkQueueItems.AsNoTracking()
            join task in db.Tasks.AsNoTracking() on item.TaskId equals task.Id
            where item.ProjectId == projectId
                && (item.Status == FleetWorkQueueStatuses.Queued || item.Status == FleetWorkQueueStatuses.Dispatched)
            orderby item.Status == FleetWorkQueueStatuses.Queued ? 0 : 1, item.Position, item.Id
            select new FleetWorkQueueItemView(
                item.Id, item.ProjectId, item.TaskId, item.Position, item.QueuedBy, item.QueuedAt,
                item.TargetMachineId, item.TargetEngine, item.TargetLaneId, item.Status,
                item.DispatchedMachineId, item.DispatchedLaneId, item.DispatchedLeaseId, item.DispatchedAt,
                task.Name, item.Stage, item.Role, item.HandoffId)).ToListAsync(ct);
        return rows;
    }

    private async Task<(int Count, bool Estimate)> CountInReviewAsync(
        AppDbContext db, Project project, CancellationToken ct)
    {
        var pipeline = await db.FleetWorkQueueItems.AsNoTracking()
            .Where(i => i.ProjectId == project.Id
                && (i.Status == FleetWorkQueueStatuses.Queued || i.Status == FleetWorkQueueStatuses.Dispatched)
                && (i.Stage == FleetWorkQueueStages.Review || i.Stage == FleetWorkQueueStages.Qa))
            .Select(i => i.TaskId)
            .ToListAsync(ct);
        var counted = pipeline.ToHashSet();

        var now = clock.GetUtcNow().UtcDateTime;
        var leased = await (
            from lease in db.FleetTaskLeases.AsNoTracking()
            join task in db.Tasks.AsNoTracking() on lease.TaskId equals task.Id
            where task.Feature.ProjectId == project.Id && lease.ExpiresAt > now
            select lease.TaskId
        ).ToListAsync(ct);
        var leasedLinks = await db.ExternalWorkItemLinks.AsNoTracking()
            .Where(l => leased.Contains(l.TaskId) && l.State == ExternalLinkState.Active)
            .Select(l => new { l.TaskId, l.Url })
            .ToListAsync(ct);
        var handoffLinks = await db.FleetTaskHandoffs.AsNoTracking()
            .Where(h => leased.Contains(h.TaskId) && h.PrUrl != null && h.PrUrl != "")
            .Select(h => new { h.TaskId, Url = h.PrUrl! })
            .ToListAsync(ct);
        var attachmentLinks = await db.TaskAttachments.AsNoTracking()
            .Where(a => leased.Contains(a.TaskItemId) && a.SourceUrl != "")
            .Select(a => new { TaskId = a.TaskItemId, Url = a.SourceUrl })
            .ToListAsync(ct);

        var cache = services.GetService<GitHubReadCache>();
        var estimate = cache is null;
        foreach (var taskId in leased.Distinct())
        {
            if (counted.Contains(taskId)) continue;
            var urls = leasedLinks.Where(l => l.TaskId == taskId && !string.IsNullOrWhiteSpace(l.Url)).Select(l => l.Url!)
                .Concat(handoffLinks.Where(h => h.TaskId == taskId).Select(h => h.Url))
                .Concat(attachmentLinks.Where(a => a.TaskId == taskId && !string.IsNullOrWhiteSpace(a.Url)).Select(a => a.Url));
            var open = false;
            var sawPull = false;
            foreach (var url in urls)
            {
                if (!TryPull(url, out var owner, out var repo, out var number)) continue;
                sawPull = true;
                if (cache is null)
                {
                    open = true;
                    break;
                }
                if (cache.TryGetFreshPull(owner, repo, number, out var pull) && pull is not null)
                {
                    if (pull.State is "open" or "draft")
                    {
                        open = true;
                        break;
                    }
                    continue;
                }
                // Cold or expired cache: count the leased PR so the cap stays conservative,
                // and refresh GitHub after this read returns.
                estimate = true;
                open = true;
                cache.RefreshPullInBackground(owner, repo, number);
                break;
            }
            if (sawPull && open)
                counted.Add(taskId);
        }

        return (counted.Count, estimate);
    }

    private static bool TryPull(string url, out string owner, out string repo, out int number)
    {
        owner = "";
        repo = "";
        number = 0;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != "github.com") return false;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length < 4 || parts[2] != "pull" || !int.TryParse(parts[3], out number)) return false;
        owner = parts[0];
        repo = parts[1];
        return owner.Length > 0 && repo.Length > 0 && number > 0;
    }

    private static FleetWorkQueueView ToView(
        Project project, IReadOnlyList<FleetWorkQueueItemView> items, int inReview, bool estimate, int assignedMachineCount)
    {
        var queued = items.Count(i => i.Status == FleetWorkQueueStatuses.Queued);
        var dispatched = items.Count(i => i.Status == FleetWorkQueueStatuses.Dispatched);
        var capped = inReview >= project.FleetMaxInReview;
        string? reason = null;
        if (assignedMachineCount <= 0) reason = FleetQueueReasons.MachineNotAssigned;
        else if (capped) reason = FleetQueueReasons.BuildCapped;
        else if (queued == 0) reason = FleetQueueReasons.QueueEmpty;
        return new(project.Id, project.FleetQueueOnly, items, queued, dispatched,
            project.FleetMaxInReview, inReview, capped, estimate, assignedMachineCount, reason,
            FleetQueueReasons.ProjectText(assignedMachineCount, queued, dispatched, capped, inReview, project.FleetMaxInReview),
            FleetRepoResolver.ResolveProjectDefault(project),
            FleetRepoResolver.NormalizeBranch(project.FleetDefaultBranch), project.FleetMergedIsEnough);
    }

    private static async Task<int> NextPositionAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var max = await db.FleetWorkQueueItems
            .Where(i => i.ProjectId == projectId && i.Status == FleetWorkQueueStatuses.Queued)
            .Select(i => (int?)i.Position)
            .MaxAsync(ct);
        return (max ?? 0) + 1;
    }

    internal static void Mark(FleetWorkQueueItem item, string status, DateTime now)
    {
        item.Status = status;
        item.UpdatedAt = now;
    }

    private static string Actor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? "owner" : actor.Trim();

    internal async Task<T> WithGate<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    private async Task WithGate(Func<Task> action, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { Gate.Release(); }
    }
}
