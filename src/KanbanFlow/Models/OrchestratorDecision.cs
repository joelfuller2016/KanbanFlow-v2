namespace KanbanFlow.Models;

public sealed class OrchestratorDecision
{
    public int Id { get; set; }
    public DateTime At { get; set; }
    public required string Actor { get; set; }
    public required string Kind { get; set; }
    public int? TaskId { get; set; }
    public int? ProjectId { get; set; }
    public string? MachineId { get; set; }
    public string? LaneId { get; set; }
    public required string Summary { get; set; }
    public string? Reason { get; set; }
    public bool Reversible { get; set; }
    public string? ReverseAction { get; set; }
    public string? ReverseArgsJson { get; set; }
    public int? ReversedById { get; set; }
    public string Audience { get; set; } = "orchestrator";
    public string Status { get; set; } = "done";
    public DateTime? DeferredUntil { get; set; }
    public string? Recommendation { get; set; }
    public double? AmountUsd { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public string? OwnerNote { get; set; }
}
