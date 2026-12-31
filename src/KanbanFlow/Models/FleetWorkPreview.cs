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

    /// <summary>True when the lane said that it has no card. Deleting the card empties <see cref="TaskId"/> too, but not this.</summary>
    public bool TaskIdCleared { get; set; }

    /// <summary>The card that newer evidence than any sent card had given the slot when this preview was captured.</summary>
    public int? HolderTaskId { get; set; }
    public DateTime? HolderAt { get; set; }

    /// <summary>True when only a claim that may mean another machine of this name led to the present card.</summary>
    public bool HolderInferred { get; set; }

    /// <summary>The card, or with only a time the lack of one, that is known without that claim.</summary>
    public int? StatedTaskId { get; set; }
    public DateTime? StatedAt { get; set; }

    /// <summary>When the run began that is known without that claim.</summary>
    public DateTime? StatedSince { get; set; }

    /// <summary>The project and the key of that run. See <see cref="RunProjectId"/> and <see cref="RunKey"/>.</summary>
    public int? StatedProjectId { get; set; }
    public string? StatedRunKey { get; set; }

    /// <summary>When the slot's present run began or was first seen. Null while its card is not known.</summary>
    public DateTime? CardSince { get; set; }

    /// <summary>The project that a lane without a card gave for its present run, kept while later previews leave it out.</summary>
    public int? RunProjectId { get; set; }

    /// <summary>What began the present run. Two runs can begin at the same time, so image addresses use this and not only the time.</summary>
    public string? RunKey { get; set; }

    /// <summary>The name the lane in this slot last gave itself, kept while later previews leave it out.</summary>
    public string? LaneName { get; set; }

    /// <summary>When the slot first gave this name. A slot that reports under it afterwards too is another lane, not the one that moved.</summary>
    public DateTime? LaneNameSince { get; set; }

    /// <summary>The event of the write whose output this is. Null on a row that an older version wrote.</summary>
    public int? EventId { get; set; }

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

    /// <summary>How often the output was replaced. Two writes can have the same times, so image addresses use this.</summary>
    public int WriteCount { get; set; }
}
