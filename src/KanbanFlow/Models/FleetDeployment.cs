namespace KanbanFlow.Models;

/// <summary>Heystack Hub's deployment receipt for a single card, environment and build.</summary>
public sealed class FleetDeployment
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public required string Environment { get; set; }
    public required string BuildId { get; set; }
    public required string Sha { get; set; }
    public required string Url { get; set; }
    public required string Status { get; set; }
    public DateTime ReceivedAt { get; set; }
    public string? ComparedMergeSha { get; set; }
    public bool ContainsMerge { get; set; }
}
