namespace KanbanFlow.Models;

/// <summary>
/// One dated piece of evidence about a Fleet slot. The latest payload and the latest PC heartbeat are replaced in place,
/// so what they said about the slot's card and lane name is kept here with the time it describes. Lease intervals are
/// already kept in <see cref="FleetTaskLease"/> and <see cref="FleetTaskLeaseHistory"/>.
/// </summary>
public sealed class FleetSlotEvent
{
    public int Id { get; set; }

    /// <summary>One of <see cref="FleetSlotEventKinds"/>.</summary>
    public required string Kind { get; set; }
    public required string MachineId { get; set; }

    /// <summary>The slot id, or for a heartbeat or claim whatever name it used for the lane.</summary>
    public required string LaneId { get; set; }

    /// <summary>
    /// The slot that a heartbeat or claim was about, when that is settled and <see cref="LaneId"/> does not name it: an
    /// unnamed heartbeat of the only running lane, or a lane name whose previews have since been dropped.
    /// </summary>
    public string? SlotId { get; set; }

    /// <summary>True for a claim whose text gave only a machine name, so it may mean the VM of that name instead.</summary>
    public bool MachineInferred { get; set; }

    /// <summary>The time the evidence describes, never later than <see cref="ReceivedAt"/>.</summary>
    public DateTime At { get; set; }

    /// <summary>The capture time as the sender gave it. It is later than <see cref="ReceivedAt"/> when that clock ran ahead.</summary>
    public DateTime ReportedAt { get; set; }
    public DateTime ReceivedAt { get; set; }

    /// <summary>
    /// The card. No foreign key, so deleting a card never turns this into a statement that there is none. A heartbeat
    /// without one says that the lane stopped.
    /// </summary>
    public int? TaskId { get; set; }

    /// <summary>True when a preview sent taskId, even as null. Null then means that the lane has no card.</summary>
    public bool TaskIdSent { get; set; }

    /// <summary>True when the first line of a preview stated a card or "no linked card".</summary>
    public bool HeaderSent { get; set; }
    public int? HeaderTaskId { get; set; }

    /// <summary>A card that a preview only mentions in its text.</summary>
    public int? TextTaskId { get; set; }

    /// <summary>The lane name a preview gave its slot.</summary>
    public string? LaneName { get; set; }

    /// <summary>The project a preview named in its first line or summary. With the name it tells one cardless lane from the next.</summary>
    public int? ProjectId { get; set; }

    /// <summary>Since when the slot had reported without a longer silence. Kept here, since the previews that show it are dropped.</summary>
    public DateTime? OccupiedSince { get; set; }

    /// <summary>Since when the slot had used its present lane name in that time.</summary>
    public DateTime? NamedSince { get; set; }
}

public static class FleetSlotEventKinds
{
    public const string Preview = "preview";
    public const string Heartbeat = "heartbeat";
    public const string Claim = "claim";
}
