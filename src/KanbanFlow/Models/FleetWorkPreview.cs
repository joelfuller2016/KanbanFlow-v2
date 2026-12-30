namespace KanbanFlow.Models;

/// <summary>Latest live work preview for one Fleet lane. A newer upload replaces the previous row.</summary>
public sealed class FleetWorkPreview
{
    public int Id { get; set; }
    public required string MachineId { get; set; }
    public required string LaneId { get; set; }
    public int? TaskId { get; set; }

    /// <summary>True when the latest write sent <see cref="TaskId"/> itself, false when an earlier write's card was kept.</summary>
    public bool TaskIdSent { get; set; }
    public required string Kind { get; set; }
    public string? SummaryText { get; set; }
    public string? TerminalTail { get; set; }
    public string? DiffSummary { get; set; }
    public string? ContentType { get; set; }
    public byte[]? ImageBytes { get; set; }
    public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
