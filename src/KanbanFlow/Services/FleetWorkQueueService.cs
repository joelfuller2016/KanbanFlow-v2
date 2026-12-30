using KanbanFlow.Models;

namespace KanbanFlow.Services;

public sealed record FleetNextRequest(
    string? MachineId, string? LaneId, string? Engine, int? ProjectId, string? Actor,
    string? Role = null, string? Stage = null);

public sealed record FleetNextOutcome(FleetAssignResult? Result, string? Reason);

/// <summary>
/// Runner entry point: take the next matching queued card and claim it through
/// <see cref="FleetAssignService"/>.
/// </summary>
public sealed class FleetWorkQueueService(
    FleetWorkQueueStore queue,
    FleetAssignService assign)
{
    public const string BuildCappedReason = "build-capped";
    public const string DiskLowReason = "disk-low";

    public async Task<FleetNextOutcome> NextAsync(FleetNextRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.MachineId))
            throw new ValidationException("machineId is required.");
        if (string.IsNullOrWhiteSpace(request.LaneId))
            throw new ValidationException("laneId is required.");
        var engine = string.IsNullOrWhiteSpace(request.Engine) ? "codex" : request.Engine.Trim().ToLowerInvariant();
        if (engine is not ("claude" or "codex" or "agy" or "gsd"))
            throw new ValidationException("engine must be claude, codex, agy, or gsd.");

        var machineId = FleetAssignmentStore.NormalizeMachineId(request.MachineId);
        var laneId = FleetCoordination.NormalizeLaneId(request.LaneId);
        var actor = string.IsNullOrWhiteSpace(request.Actor) ? $"{machineId}/{laneId}" : request.Actor.Trim();
        string role;
        string? stage;
        try
        {
            role = FleetWorkQueueRoles.Normalize(request.Role);
            stage = string.IsNullOrWhiteSpace(request.Stage) ? null : FleetWorkQueueStages.Normalize(request.Stage);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new ValidationException(ex.Message);
        }

        var taken = await queue.TryTakeMatchingAsync(machineId, laneId, engine, request.ProjectId, role, stage, ct);
        if (taken.Item is null)
            return new(null, taken.DiskLow ? DiskLowReason : taken.BuildCapped ? BuildCappedReason : null);

        try
        {
            var result = await assign.ExecuteAsync(new(
                taken.Item.TaskId, machineId, engine, laneId, actor, "claim", null, null,
                Transfer: false, OwnerAssigned: false, FromQueue: true), ct);
            await queue.MarkDispatchedAsync(taken.Item.TaskId, machineId, laneId, result.LeaseId, ct);
            return new(result, null);
        }
        catch
        {
            await queue.RevertDispatchAsync(taken.Item.Id, machineId, laneId, ct);
            throw;
        }
    }
}
