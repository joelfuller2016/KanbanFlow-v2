namespace KanbanFlow.Models;

/// <summary>A project-scoped shared memory note that Claude, Codex and GSD lanes can read and write.</summary>
public sealed class FleetProjectMemoryNote
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public required string Title { get; set; }
    public required string Content { get; set; }
    public required string Author { get; set; }
    public string? Provider { get; set; }
    public string? Tags { get; set; }
    /// <summary>Optional card this note is attached to. Null keeps the note project-scoped.</summary>
    public int? TaskId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int? SupersededById { get; set; }
}

/// <summary>A structured lane handoff recorded against one board card.</summary>
public sealed class FleetTaskHandoff
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public string? MachineId { get; set; }
    public required string AgentName { get; set; }
    public string? Provider { get; set; }
    public required string Summary { get; set; }
    public string? NextStep { get; set; }
    public string? Branch { get; set; }
    public string? PrUrl { get; set; }
    public string? IssueUrl { get; set; }
    public string? Status { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? WorktreePath { get; set; }
    public string? TestsRun { get; set; }
    public string? WhatsLeft { get; set; }
    public string? Risks { get; set; }
    public string? HowToVerify { get; set; }
    public string? DriveNotesUrl { get; set; }
    public string? Stage { get; set; }
    public string? Outcome { get; set; }
    public string? Environment { get; set; }
    /// <summary>True when this row is a required stage handoff packet.</summary>
    public bool Packet { get; set; }
}

/// <summary>A timed exclusive lease on a card, renewed by heartbeat and reclaimed after expiry or rate-limit failover.</summary>
public sealed class FleetTaskLease
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public required string MachineId { get; set; }
    public required string LaneId { get; set; }
    public string? Provider { get; set; }
    public int TtlSeconds { get; set; }
    public DateTime AcquiredAt { get; set; } = DateTime.UtcNow;
    public DateTime HeartbeatAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }

    /// <summary>Another number after every acquisition and renewal. Two of them can have the same times, so an undo tells its own by this.</summary>
    public int Revision { get; set; }
}

/// <summary>A completed timed lease kept so the card activity thread can show past holders.</summary>
public sealed class FleetTaskLeaseHistory
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public required string MachineId { get; set; }
    public required string LaneId { get; set; }
    public string? Provider { get; set; }
    public int TtlSeconds { get; set; }
    public DateTime AcquiredAt { get; set; }
    public DateTime HeartbeatAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime EndedAt { get; set; }
    public required string EndReason { get; set; }
    /// <summary>The lease row this history archived. Null on rows written before the column existed.</summary>
    public int? LeaseId { get; set; }
}
