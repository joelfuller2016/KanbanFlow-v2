namespace KanbanFlow.Models;

public sealed class FleetPhaseEvent
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public required string MachineId { get; set; }
    public required string LaneId { get; set; }
    public int LeaseId { get; set; }
    public required string Phase { get; set; }
    public string? Reason { get; set; }
    public string? Detail { get; set; }
    public DateTime OccurredAt { get; set; }
    public DateTime ReceivedAt { get; set; }
}
