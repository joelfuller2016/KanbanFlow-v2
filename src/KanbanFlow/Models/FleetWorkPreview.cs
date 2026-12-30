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

    /// <summary>
    /// The capture time of the write that last sent <see cref="TaskId"/>, kept while later writes omit it. Null when no
    /// write sent it, or when newer evidence cleared the card.
    /// </summary>
    public DateTime? TaskIdAt { get; set; }

    /// <summary>The card that newer evidence than any sent card had given the slot when this preview was captured.</summary>
    public int? HolderTaskId { get; set; }
    public DateTime? HolderAt { get; set; }

    /// <summary>When the slot changed to its present card, or to none. Null when nothing else is known of the slot.</summary>
    public DateTime? CardSince { get; set; }

    /// <summary>The name the lane in this slot last gave itself, kept while later previews leave it out.</summary>
    public string? LaneName { get; set; }

    /// <summary>When the slot first gave this name. A slot that reports under it afterwards too is another lane, not the one that moved.</summary>
    public DateTime? LaneNameSince { get; set; }

    /// <summary>The capture time as sent. It differs from <see cref="CapturedAt"/> only when the sender's clock ran ahead.</summary>
    public DateTime? ReportedAt { get; set; }

    public required string Kind { get; set; }
    public string? SummaryText { get; set; }
    public string? TerminalTail { get; set; }
    public string? DiffSummary { get; set; }
    public string? ContentType { get; set; }
    public byte[]? ImageBytes { get; set; }

    /// <summary>When the preview was captured, never later than its arrival.</summary>
    public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
