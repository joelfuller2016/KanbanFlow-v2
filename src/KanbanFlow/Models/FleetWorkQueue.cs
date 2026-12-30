namespace KanbanFlow.Models;

/// <summary>One owner-queued card in a project's Fleet work queue.</summary>
public sealed class FleetWorkQueueItem
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int TaskId { get; set; }
    public int Position { get; set; }
    public required string QueuedBy { get; set; }
    public DateTime QueuedAt { get; set; } = DateTime.UtcNow;
    public string? TargetMachineId { get; set; }
    public string? TargetEngine { get; set; }
    public string? TargetLaneId { get; set; }
    /// <summary>Pipeline stage this item is waiting for: build, review, qa, or deploy.</summary>
    public string Stage { get; set; } = FleetWorkQueueStages.Build;
    /// <summary>Role that may take this item: dev, reviewer, qa, or deployer.</summary>
    public string Role { get; set; } = FleetWorkQueueRoles.Dev;
    /// <summary>Optional future handoff packet id. Unused until the handoff pipeline lands.</summary>
    public int? HandoffId { get; set; }
    public required string Status { get; set; }
    public string? DispatchedMachineId { get; set; }
    public string? DispatchedLaneId { get; set; }
    public int? DispatchedLeaseId { get; set; }
    public DateTime? DispatchedAt { get; set; }
    /// <summary>Board status before this dispatch started work. Restored when the lease ends without completing the stage.</summary>
    public int? PreviousStatus { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public static class FleetWorkQueueStatuses
{
    public const string Queued = "queued";
    public const string Dispatched = "dispatched";
    public const string Done = "done";
    public const string Removed = "removed";

    public static bool IsActive(string? status) =>
        string.Equals(status, Queued, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, Dispatched, StringComparison.OrdinalIgnoreCase);
}

public static class FleetWorkQueueStages
{
    public const string Build = "build";
    public const string Review = "review";
    public const string Qa = "qa";
    public const string Deploy = "deploy";

    public static string Normalize(string? stage)
    {
        var value = string.IsNullOrWhiteSpace(stage) ? Build : stage.Trim().ToLowerInvariant();
        return value switch
        {
            Build or Review or Qa or Deploy => value,
            _ => throw new ArgumentOutOfRangeException(nameof(stage), "stage must be build, review, qa, or deploy.")
        };
    }
}

public static class FleetWorkQueueRoles
{
    public const string Dev = "dev";
    public const string Reviewer = "reviewer";
    public const string Qa = "qa";
    public const string Deployer = "deployer";

    public static string Normalize(string? role)
    {
        var value = string.IsNullOrWhiteSpace(role) ? Dev : role.Trim().ToLowerInvariant();
        return value switch
        {
            Dev or Reviewer or Qa or Deployer => value,
            _ => throw new ArgumentOutOfRangeException(nameof(role), "role must be dev, reviewer, qa, or deployer.")
        };
    }

    public static string? NormalizeOptional(string? role) =>
        string.IsNullOrWhiteSpace(role) ? null : Normalize(role);
}
