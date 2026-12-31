using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow.Services;

public sealed record FleetAssignRequest(
    int TaskId,
    string? MachineId,
    string? Engine,
    string? LaneId,
    string? Actor,
    string? Mode,
    string? PrUrl,
    string? IssueUrl,
    bool Transfer = false,
    bool OwnerAssigned = false,
    bool FromQueue = false,
    string? Reason = null);

public sealed record FleetAssignResult(
    int TaskId, int? LeaseId, string? MachineId, string? Engine, string? LaneId,
    string? Assignee, string Status, DateTime? ExpiresAt);

public sealed class FleetAssignService(
    IDbContextFactory<AppDbContext> factory,
    ITaskService tasks,
    ITaskResourceService resources,
    FleetLeaseStore leases,
    FleetAssignmentStore assignments,
    FleetHeartbeatStore heartbeats,
    TimeProvider clock,
    IServiceProvider? services = null)
{
    private FleetWorkQueueStore? Queue => services?.GetService<FleetWorkQueueStore>();
    private FleetHandoffPipelineService? Pipeline => services?.GetService<FleetHandoffPipelineService>();
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<FleetAssignResult> ExecuteAsync(FleetAssignRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TaskId <= 0)
            throw new ValidationException("taskId is required.");
        var mode = NormalizeMode(request.Mode);
        var actor = string.IsNullOrWhiteSpace(request.Actor) ? "fleet-assign" : request.Actor.Trim();
        if (actor.Length > 200)
            throw new ValidationException("actor must be at most 200 characters.");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SqliteConcurrency.ExecuteWithRetryAsync(
                () => ExecuteOnceAsync(request, mode, actor, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<FleetAssignResult> ExecuteOnceAsync(
        FleetAssignRequest request, string mode, string actor, CancellationToken ct)
    {
        var prUrl = FleetCoordination.NormalizeGitHubUrl(request.PrUrl, "Pull request URL");
        var issueUrl = FleetCoordination.NormalizeGitHubUrl(request.IssueUrl, "Issue URL");

        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking()
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == request.TaskId, ct)
            ?? throw new TaskNotFoundException(request.TaskId);

        if (mode == "release")
            return await ReleaseAsync(task, request, actor, ct);

        if (mode == "claim" && Queue != null)
        {
            var existingLease = await leases.GetAsync(task.Id, ct);
            var reclaim = existingLease != null
                && (string.IsNullOrWhiteSpace(request.LaneId)
                    || string.Equals(existingLease.LaneId, request.LaneId, StringComparison.OrdinalIgnoreCase));
            if (!reclaim)
                await Queue.EnsureClaimAllowedAsync(task.Id, task.Feature.ProjectId, request.OwnerAssigned, request.FromQueue, ct);
        }

        var engine = NormalizeEngine(request.Engine);
        var machineId = await ResolveMachineAsync(request.MachineId, task, engine, ct);
        var transfer = request.Transfer || mode is "reassign" or "transfer";
        var existing = await leases.GetAsync(task.Id, ct);
        await EnsureAssignedCapacityAsync(machineId, task, existing, ct);
        var laneId = string.IsNullOrWhiteSpace(request.LaneId)
            ? await AllocateLaneAsync(machineId, engine, task.Id, existing, ct)
            : FleetCoordination.NormalizeLaneId(request.LaneId);
        var assignee = FormatAssignee(machineId, engine, laneId);
        var provider = engine switch
        {
            "claude" => "Claude",
            "codex" => "Codex",
            _ => "GSD"
        };

        var previous = new TaskSnapshot(task.Assignee, task.Status, task.ClaimedBy, task.ClaimedAt);
        var lastEvent = await FleetSlotLedger.LastEventAsync(db, ct);
        var dispatch = Queue is null ? null : await Queue.DispatchOfAsync(task.Id, ct);
        var createdLinks = new List<int>();
        FleetTaskLeaseView? released = null;
        if (transfer && existing != null && !SameHolder(existing, machineId, laneId))
        {
            await leases.ReleaseAsync(task.Id, new(existing.MachineId, existing.LaneId, Transfer: true), ct);
            released = existing;
            if (!string.IsNullOrWhiteSpace(task.ClaimedBy))
            {
                try { await tasks.ReleaseAsync(task.Id, task.ClaimedBy, ct); }
                catch (TaskClaimConflictException) { }
            }
        }

        FleetLeaseAcquisition? taken = null;
        try
        {
            taken = await leases.TakeAsync(task.Id, new(machineId, laneId, provider), ct);
            var lease = taken.Lease;
            var startWork = mode == "claim";
            var updated = await tasks.AssignAsync(task.Id, assignee, actor, claim: true, startWork, ct);
            await LinkAsync(task.Id, prUrl, "Pull request", actor, createdLinks, ct);
            await LinkAsync(task.Id, issueUrl, "Issue", actor, createdLinks, ct);

            if (Queue != null)
                await Queue.MarkDispatchedAsync(task.Id, machineId, laneId, lease.Id, ct);

            // Last, since only an assignment that went through says anything about the slot.
            await FleetSlotLedger.RememberClaimAsync(db, machineId, laneId, task.Id,
                updated.ClaimedAt ?? lease.AcquiredAt, clock.GetUtcNow().UtcDateTime, ct);
            return new(updated.Id, lease.Id, machineId, engine, laneId, updated.Assignee,
                updated.Status.ToString(), lease.ExpiresAt);
        }
        catch
        {
            // A caller that went away must not stop the undo.
            await CompensateAsync(task.Id, previous, actor, taken, released, dispatch, createdLinks, CancellationToken.None);
            // A preview that arrived meanwhile can have been given the card, and can have kept the claim as evidence.
            if (taken is not null)
            {
                try
                {
                    await using var undo = await factory.CreateDbContextAsync(CancellationToken.None);
                    await FleetSlotLedger.ForgetClaimAsync(undo, machineId, laneId, task.Id, lastEvent, previous.ClaimedAt ?? DateTime.MinValue,
                        clock.GetUtcNow().UtcDateTime, CancellationToken.None);
                }
                catch (Exception) { }
            }
            throw;
        }
    }

    private async Task CompensateAsync(
        int taskId,
        TaskSnapshot previous,
        string actor,
        FleetLeaseAcquisition? taken,
        FleetTaskLeaseView? released,
        FleetWorkQueueItem? dispatch,
        IReadOnlyList<int> createdLinks,
        CancellationToken ct)
    {
        foreach (var attachmentId in createdLinks)
        {
            try { await resources.DeleteAttachmentAsync(attachmentId, actor, ct); }
            catch (Exception) { }
        }

        if (taken != null)
        {
            // Acquiring a lease that this lane already holds only renews it, and the work under it goes on.
            try { await leases.UndoAsync(taken, keepDispatch: released != null, ct); }
            catch (Exception) { }
        }

        // The queue follows the lease that is in force again. A new lease that was undone has put the item back in the queue.
        var held = taken?.Before?.Id;
        if (released != null)
        {
            try { held = await leases.RestoreTransferredAsync(released, ct); }
            catch (Exception) { }
        }
        if (Queue != null && dispatch != null && held != null)
        {
            try { await Queue.RestoreDispatchAsync(dispatch, released != null && dispatch.DispatchedLeaseId == released.Id ? held : dispatch.DispatchedLeaseId, taken?.Lease.Id, ct); }
            catch (Exception) { }
        }

        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var current = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);
            if (current == null) return;

            if (current.Status != previous.Status)
                await tasks.ChangeStatusAsync(taskId, previous.Status, actor, ct);

            if (!string.Equals(current.Assignee, previous.Assignee, StringComparison.Ordinal)
                || !string.Equals(current.ClaimedBy, previous.ClaimedBy, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(current.ClaimedBy)
                    && !string.Equals(current.ClaimedBy, previous.ClaimedBy, StringComparison.Ordinal))
                {
                    try { await tasks.ReleaseAsync(taskId, current.ClaimedBy, ct); }
                    catch (Exception) { }
                }

                await tasks.AssignAsync(taskId, previous.Assignee, actor, claim: false, startWork: false, ct);

                if (!string.IsNullOrWhiteSpace(previous.ClaimedBy))
                {
                    try
                    {
                        await tasks.AssignAsync(taskId, previous.Assignee ?? previous.ClaimedBy, previous.ClaimedBy,
                            claim: true, startWork: false, ct);
                    }
                    catch (Exception) { }
                }
            }

            // The claim goes back to when it was made. Its time says when the work in the slot began.
            if (!string.IsNullOrWhiteSpace(previous.ClaimedBy)
                && await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId && t.ClaimedBy == previous.ClaimedBy, ct) is { } claimed && claimed.ClaimedAt != previous.ClaimedAt)
            {
                claimed.ClaimedAt = previous.ClaimedAt;
                await db.SaveChangesWithAuditAsync(actor, ct);
            }
        }
        catch (Exception) { }
    }

    private async Task<FleetAssignResult> ReleaseAsync(
        TaskItem task, FleetAssignRequest request, string actor, CancellationToken ct)
    {
        var existing = await leases.GetAsync(task.Id, ct);
        if (existing != null)
        {
            var machineId = string.IsNullOrWhiteSpace(request.MachineId) || IsAuto(request.MachineId)
                ? existing.MachineId
                : FleetAssignmentStore.NormalizeMachineId(request.MachineId);
            var laneId = string.IsNullOrWhiteSpace(request.LaneId) ? existing.LaneId : request.LaneId;
            await leases.ReleaseAsync(task.Id, new(machineId, laneId, Reason: request.Reason), ct);
        }

        if (!string.IsNullOrWhiteSpace(task.ClaimedBy))
        {
            try { await tasks.ReleaseAsync(task.Id, task.ClaimedBy, ct); }
            catch (TaskClaimConflictException) { }
        }

        var cleared = await tasks.AssignAsync(task.Id, null, actor, claim: false, startWork: false, ct);
        if (existing == null)
        {
            if (FleetLeaseReleaseReasons.IsFailed(request.Reason))
            {
                if (Queue != null)
                    await Queue.OnLeaseReleasedAsync(task.Id, ct);
            }
            else if (Pipeline != null && await Pipeline.IsPipelineCardAsync(task.Id, ct)
                && await Pipeline.HasCompletedPacketAsync(task.Id, ct))
                await Pipeline.OnReleasedAsync(task.Id, ct);
            else if (Queue != null)
                await Queue.OnLeaseReleasedAsync(task.Id, ct);
        }
        return new(cleared.Id, null, existing?.MachineId, request.Engine, existing?.LaneId,
            cleared.Assignee, cleared.Status.ToString(), null);
    }

    private async Task<string> ResolveMachineAsync(string? machineId, TaskItem task, string engine, CancellationToken ct)
    {
        if (!IsAuto(machineId))
            return FleetAssignmentStore.NormalizeMachineId(machineId ?? "");

        var assigned = (await assignments.ListAsync(task.Feature.ProjectId, ct: ct))
            .Where(a => a.Enabled)
            .ToArray();
        if (assigned.Length == 0)
            throw new ValidationException("No online PC assigned to this project has free capacity.");

        var now = clock.GetUtcNow();
        var beats = (await heartbeats.ListAsync(ct)).ToDictionary(h => h.MachineName, StringComparer.OrdinalIgnoreCase);
        var active = await leases.ListActiveAsync(ct);
        var machines = (await assignments.ListMachinesAsync(ct))
            .ToDictionary(m => m.MachineId, StringComparer.OrdinalIgnoreCase);
        var provider = engine switch { "claude" => "Claude", "codex" => "Codex", _ => null };
        var card = new FleetCardRouting(
            task.Id, task.Feature.ProjectId, FleetRouting.NormalizeRole(task.AssignedRole),
            FleetRouting.ParseRequiredCapabilities(task.RequiredCapabilities),
            string.IsNullOrWhiteSpace(task.PreferredCli) ? null : FleetRouting.OptionalCli(task.PreferredCli));

        var ranked = assigned
            .Select(assignment =>
            {
                var name = assignment.MachineId.Length > 3 ? assignment.MachineId[3..] : assignment.MachineId;
                beats.TryGetValue(name, out var beat);
                var online = beat != null && heartbeats.IsFresh(beat, now);
                var used = CountProjectLeases(active, assignment.MachineId, task.Feature.ProjectId);
                var machineUsed = CountMachineLeases(active, assignment.MachineId);
                var free = machineUsed >= FleetAssignmentStore.MaxLaneCap
                    ? 0
                    : Math.Max(0, assignment.MaxLanes - used);
                var engineOk = provider == null
                    || assignment.Providers.Count == 0
                    || assignment.Providers.Contains(provider, StringComparer.OrdinalIgnoreCase);
                machines.TryGetValue(assignment.MachineId, out var machine);
                var eligibility = FleetRouting.Evaluate(
                    assignment.MachineId,
                    machine?.Capabilities ?? [],
                    machine?.Roles ?? [FleetRouting.DefaultRole],
                    assignment.Roles ?? [],
                    machine?.PreferredCli,
                    card);
                return (assignment, online, free, engineOk, eligible: eligibility.Eligible);
            })
            .Where(row => row.online && row.free > 0 && row.engineOk && row.eligible)
            .OrderByDescending(row => row.free)
            .ThenByDescending(row => row.assignment.Priority)
            .ThenBy(row => row.assignment.MachineId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ranked.Length == 0)
            throw new ValidationException("No online PC assigned to this project has free capacity.");
        return ranked[0].assignment.MachineId;
    }

    private async Task EnsureAssignedCapacityAsync(
        string machineId, TaskItem task, FleetTaskLeaseView? existing, CancellationToken ct)
    {
        var assignment = (await assignments.ListAsync(task.Feature.ProjectId, ct: ct))
            .FirstOrDefault(a => a.Enabled
                && string.Equals(a.MachineId, machineId, StringComparison.OrdinalIgnoreCase));
        if (assignment is null)
            throw new ValidationException($"{machineId} is not assigned to this project.");

        var active = (await leases.ListActiveAsync(ct))
            .Where(lease =>
                string.Equals(lease.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
                && lease.TaskId != task.Id
                && (existing == null || lease.Id != existing.Id))
            .ToArray();
        var used = active.Count(lease => lease.ProjectId == task.Feature.ProjectId);
        if (used >= assignment.MaxLanes || active.Length >= FleetAssignmentStore.MaxLaneCap)
            throw new ValidationException($"{machineId} has no free lanes.");
    }

    private async Task<string> AllocateLaneAsync(
        string machineId, string engine, int taskId, FleetTaskLeaseView? existing, CancellationToken ct)
    {
        if (existing != null
            && string.Equals(existing.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
            && LaneMatchesEngine(existing.LaneId, engine))
            return existing.LaneId;

        var prefix = LanePrefix(machineId);
        var used = (await leases.ListActiveAsync(ct))
            .Where(l => string.Equals(l.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
                && l.TaskId != taskId)
            .Select(l => l.LaneId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var index = 1; index <= FleetAssignmentStore.MaxLaneCap; index++)
        {
            var candidate = FleetCoordination.NormalizeLaneId($"{prefix}-{engine}-{index}");
            if (!used.Contains(candidate))
                return candidate;
        }

        throw new ValidationException($"No unused {engine} lane is available on {machineId}.");
    }

    private async Task LinkAsync(
        int taskId, string? url, string title, string actor, List<int> created, CancellationToken ct)
    {
        if (url == null) return;
        var saved = await resources.AddLinkAsync(taskId, url, title, "Linked from fleet assign.", actor, ct);
        created.Add(saved.Id);
    }

    private static string NormalizeMode(string? mode)
    {
        var value = string.IsNullOrWhiteSpace(mode) ? "assign" : mode.Trim().ToLowerInvariant();
        return value switch
        {
            "assign" or "claim" or "release" or "reassign" or "transfer" => value,
            _ => throw new ValidationException("mode must be assign, claim, release, or reassign.")
        };
    }

    private static string NormalizeEngine(string? engine)
    {
        var value = string.IsNullOrWhiteSpace(engine) ? "codex" : engine.Trim().ToLowerInvariant();
        return value switch
        {
            "claude" or "codex" or "agy" or "gsd" => value,
            _ => throw new ValidationException("engine must be claude, codex, agy, or gsd.")
        };
    }

    private static bool IsAuto(string? machineId) =>
        string.Equals(machineId?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);

    private static int CountProjectLeases(IReadOnlyList<FleetTaskLeaseView> active, string machineId, int projectId) =>
        active.Count(lease =>
            lease.ProjectId == projectId
            && string.Equals(lease.MachineId, machineId, StringComparison.OrdinalIgnoreCase));

    private static int CountMachineLeases(IReadOnlyList<FleetTaskLeaseView> active, string machineId) =>
        active.Count(lease => string.Equals(lease.MachineId, machineId, StringComparison.OrdinalIgnoreCase));

    private static bool SameHolder(FleetTaskLeaseView lease, string machineId, string laneId) =>
        string.Equals(lease.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(lease.LaneId, laneId, StringComparison.OrdinalIgnoreCase);

    private static bool LaneMatchesEngine(string laneId, string engine) =>
        laneId.Contains($"-{engine}-", StringComparison.OrdinalIgnoreCase)
        || laneId.StartsWith($"{engine}-", StringComparison.OrdinalIgnoreCase);

    private static string LanePrefix(string machineId)
    {
        var name = machineId.Length > 3 ? machineId[3..] : machineId;
        return name.Length <= 2 ? name : name[..2];
    }

    public static string FormatAssignee(string machineId, string engine, string laneId)
    {
        // A VM can have the name of a PC, so it keeps its kind.
        var name = FleetSlotId.IsVm(machineId) || machineId.Length <= 3 ? machineId : machineId[3..];
        var label = engine switch
        {
            "claude" => "Claude",
            "codex" => "Codex",
            "agy" => "agy",
            _ => "GSD"
        };
        return $"{name} · {label} · {laneId}";
    }

    private sealed record TaskSnapshot(string? Assignee, WorkStatus Status, string? ClaimedBy, DateTime? ClaimedAt);
}
