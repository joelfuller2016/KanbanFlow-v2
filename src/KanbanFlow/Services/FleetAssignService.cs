using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record FleetAssignRequest(
    int TaskId,
    string? MachineId,
    string? Engine,
    string? LaneId,
    string? Actor,
    string? Mode,
    string? PrUrl,
    string? IssueUrl);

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
    TimeProvider clock)
{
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
        await using var db = await factory.CreateDbContextAsync(ct);
        var task = await db.Tasks.AsNoTracking()
            .Include(t => t.Feature)
            .FirstOrDefaultAsync(t => t.Id == request.TaskId, ct)
            ?? throw new TaskNotFoundException(request.TaskId);
        var projectId = task.Feature.ProjectId;

        if (mode == "release")
            return await ReleaseAsync(task, request, actor, ct);

        var engine = NormalizeEngine(request.Engine);
        var machineId = await ResolveMachineAsync(request.MachineId, projectId, engine, ct);
        var laneId = string.IsNullOrWhiteSpace(request.LaneId)
            ? DefaultLane(machineId, engine)
            : FleetCoordination.NormalizeLaneId(request.LaneId);
        var assignee = FormatAssignee(machineId, engine, laneId);
        var provider = engine switch
        {
            "claude" => "Claude",
            "codex" => "Codex",
            _ => "GSD"
        };

        var lease = await leases.AcquireAsync(task.Id, new(machineId, laneId, provider), ct);
        try
        {
            var startWork = mode == "claim";
            var updated = await tasks.AssignAsync(task.Id, assignee, actor, claim: true, startWork, ct);
            await LinkAsync(task.Id, request.PrUrl, "Pull request", actor, ct);
            await LinkAsync(task.Id, request.IssueUrl, "Issue", actor, ct);

            return new(updated.Id, lease.Id, machineId, engine, laneId, updated.Assignee,
                updated.Status.ToString(), lease.ExpiresAt);
        }
        catch
        {
            try { await leases.ReleaseAsync(task.Id, new(machineId, laneId), ct); }
            catch (Exception) { }
            throw;
        }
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
            await leases.ReleaseAsync(task.Id, new(machineId, laneId), ct);
        }

        if (!string.IsNullOrWhiteSpace(task.ClaimedBy))
        {
            try { await tasks.ReleaseAsync(task.Id, task.ClaimedBy, ct); }
            catch (TaskClaimConflictException) { }
        }

        var cleared = await tasks.AssignAsync(task.Id, null, actor, claim: false, startWork: false, ct);
        return new(cleared.Id, null, existing?.MachineId, request.Engine, existing?.LaneId,
            cleared.Assignee, cleared.Status.ToString(), null);
    }

    private async Task<string> ResolveMachineAsync(string? machineId, int projectId, string engine, CancellationToken ct)
    {
        if (!IsAuto(machineId))
            return FleetAssignmentStore.NormalizeMachineId(machineId ?? "");

        var assigned = (await assignments.ListAsync(projectId, ct: ct))
            .Where(a => a.Enabled)
            .ToArray();
        if (assigned.Length == 0)
            throw new ValidationException("No online PC assigned to this project has free capacity.");

        var now = clock.GetUtcNow();
        var beats = (await heartbeats.ListAsync(ct)).ToDictionary(h => h.MachineName, StringComparer.OrdinalIgnoreCase);
        var active = await leases.ListActiveAsync(ct);
        var provider = engine switch { "claude" => "Claude", "codex" => "Codex", _ => null };

        var ranked = assigned
            .Select(assignment =>
            {
                var name = assignment.MachineId.Length > 3 ? assignment.MachineId[3..] : assignment.MachineId;
                beats.TryGetValue(name, out var beat);
                var online = beat != null && heartbeats.IsFresh(beat, now);
                var used = active.Count(l => string.Equals(l.MachineId, assignment.MachineId, StringComparison.OrdinalIgnoreCase));
                var free = Math.Max(0, assignment.MaxLanes - used);
                var engineOk = provider == null
                    || assignment.Providers.Count == 0
                    || assignment.Providers.Contains(provider, StringComparer.OrdinalIgnoreCase);
                return (assignment, online, free, engineOk);
            })
            .Where(row => row.online && row.free > 0 && row.engineOk)
            .OrderByDescending(row => row.free)
            .ThenByDescending(row => row.assignment.Priority)
            .ThenBy(row => row.assignment.MachineId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ranked.Length == 0)
            throw new ValidationException("No online PC assigned to this project has free capacity.");
        return ranked[0].assignment.MachineId;
    }

    private async Task LinkAsync(int taskId, string? url, string title, string actor, CancellationToken ct)
    {
        var normalized = FleetCoordination.NormalizeGitHubUrl(url, title + " URL");
        if (normalized == null) return;
        await resources.AddLinkAsync(taskId, normalized, title, "Linked from fleet assign.", actor, ct);
    }

    private static string NormalizeMode(string? mode)
    {
        var value = string.IsNullOrWhiteSpace(mode) ? "assign" : mode.Trim().ToLowerInvariant();
        return value switch
        {
            "assign" or "claim" or "release" => value,
            _ => throw new ValidationException("mode must be assign, claim, or release.")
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

    private static string DefaultLane(string machineId, string engine)
    {
        var name = machineId.Length > 3 ? machineId[3..] : machineId;
        var prefix = name.Length <= 2 ? name : name[..2];
        return FleetCoordination.NormalizeLaneId($"{prefix}-{engine}-1");
    }

    public static string FormatAssignee(string machineId, string engine, string laneId)
    {
        var name = machineId.Length > 3 ? machineId[3..] : machineId;
        var label = engine switch
        {
            "claude" => "Claude",
            "codex" => "Codex",
            "agy" => "agy",
            _ => "GSD"
        };
        return $"{name} · {label} · {laneId}";
    }
}
