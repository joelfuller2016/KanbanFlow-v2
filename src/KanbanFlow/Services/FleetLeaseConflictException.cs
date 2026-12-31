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

public sealed record FleetTaskLeaseView(
    int Id, int TaskId, int ProjectId, string MachineId, string LaneId, string? Provider,
    int TtlSeconds, DateTime AcquiredAt, DateTime HeartbeatAt, DateTime ExpiresAt)
{
    /// <summary>Another number after every acquisition and renewal of this row. See <see cref="KanbanFlow.Models.FleetTaskLease.Revision"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int Revision { get; init; }

    /// <summary>True on a reservation whose lane has stopped, rather than taken up other work. Set only by the views.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LaneStopped { get; init; }

    /// <summary>What to say of a card that only this lease still ties to its slot.</summary>
    public string ReservedText() => $"Reserved — {LaneId} {(LaneStopped ? "has stopped" : "runs other work")}";
}

public sealed record FleetLeaseHeartbeatResult(FleetTaskLeaseView? Lease, bool Released, string? Reason);
