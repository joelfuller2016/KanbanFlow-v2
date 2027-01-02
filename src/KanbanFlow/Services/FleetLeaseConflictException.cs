namespace KanbanFlow.Services;

/// <summary>Thrown when a card already has a fresh lease held by another lane. REST maps this to HTTP 409.</summary>
public sealed class FleetLeaseConflictException : Exception
{
    public FleetTaskLeaseView Holder { get; }

    public FleetLeaseConflictException(FleetTaskLeaseView holder)
        : base($"Task {holder.TaskId} is leased by {holder.MachineId}/{holder.LaneId} until {holder.ExpiresAt:O}.")
    {
        Holder = holder;
    }
}

internal sealed class FleetLeaseRevokedException() : Exception(FleetLeaseStore.OwnerStop);

public sealed record FleetTaskLeaseView(
    int Id, int TaskId, int ProjectId, string MachineId, string LaneId, string? Provider,
    int TtlSeconds, DateTime AcquiredAt, DateTime HeartbeatAt, DateTime ExpiresAt);

public sealed record FleetLeaseHeartbeatResult(FleetTaskLeaseView? Lease, bool Released, string? Reason);
