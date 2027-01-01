namespace KanbanFlow.Models;

/// <summary>Required build brief for a Fleet card: goal, files, test, and done-when.</summary>
public sealed class FleetCardBrief
{
    public int TaskId { get; set; }
    public required string Goal { get; set; }
    public required string FilesToTouch { get; set; }
    public required string TestPlan { get; set; }
    public required string DoneWhen { get; set; }
    public required string UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Per-card Fleet pipeline state: stage, preferred machine, review, QA and deploy approval.</summary>
public sealed class FleetCardPipeline
{
    public int TaskId { get; set; }
    public int ProjectId { get; set; }
    /// <summary>build, review, qa, deploy, or done.</summary>
    public string Stage { get; set; } = FleetWorkQueueStages.Build;
    public string? PreferredMachineId { get; set; }
    public string? WorktreePath { get; set; }
    public string? Branch { get; set; }
    public int? LastHandoffId { get; set; }
    public string? GitHubPrUrl { get; set; }
    public string? GitHubPrState { get; set; }
    public string? GitHubHeadSha { get; set; }
    public string? GitHubReview { get; set; }
    public long? GitHubReviewId { get; set; }
    public string? GitHubChecks { get; set; }
    public string? MergeSha { get; set; }
    public bool ReviewRecorded { get; set; }
    public string? ReviewVerdict { get; set; }
    public string? ReviewNotes { get; set; }
    public string? Reviewer { get; set; }
    public string? QaEnvironment { get; set; }
    public bool? QaPassed { get; set; }
    public string? QaFindings { get; set; }
    public bool DeployApproved { get; set; }
    public string? DeployApprovedBy { get; set; }
    public DateTime? DeployApprovedAt { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Worktree and branch a runner should remove after a card is Done or merged.</summary>
public sealed class FleetCleanupItem
{
    public int Id { get; set; }
    public required string MachineId { get; set; }
    public int TaskId { get; set; }
    public string? WorktreePath { get; set; }
    public string? Branch { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ConsumedAt { get; set; }
}

public static class FleetPipelineStages
{
    public const string Done = "done";

    public static string RoleFor(string stage) => stage switch
    {
        FleetWorkQueueStages.Build => FleetWorkQueueRoles.Dev,
        FleetWorkQueueStages.Review => FleetWorkQueueRoles.Reviewer,
        FleetWorkQueueStages.Qa => FleetWorkQueueRoles.Qa,
        FleetWorkQueueStages.Deploy => FleetWorkQueueRoles.Deployer,
        _ => FleetWorkQueueRoles.Dev
    };

    public static string? Next(string stage) => stage switch
    {
        FleetWorkQueueStages.Build => FleetWorkQueueStages.Review,
        FleetWorkQueueStages.Review => FleetWorkQueueStages.Qa,
        FleetWorkQueueStages.Qa => FleetWorkQueueStages.Deploy,
        FleetWorkQueueStages.Deploy => Done,
        _ => null
    };
}

public static class FleetReviewVerdicts
{
    public const string Approved = "approved";
    public const string Changes = "changes";
    public const string Automated = "automated";
}

/// <summary>One readable Fleet milestone on a card. Routine heartbeats are never stored.</summary>
public sealed class FleetCardEvent
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public required string Kind { get; set; }
    public required string Actor { get; set; }
    public string? MachineId { get; set; }
    public string? LaneId { get; set; }
    public required string Message { get; set; }
    public string? Detail { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One done-when checklist item parsed from the card brief.</summary>
public sealed class FleetCardChecklistItem
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public int Position { get; set; }
    public required string Text { get; set; }
    public bool Done { get; set; }
    public string? DoneBy { get; set; }
    public DateTime? DoneAt { get; set; }
}

/// <summary>Last bot status update time for one lane, used for the 1-per-minute limit.</summary>
public sealed class FleetLaneUpdateLimit
{
    public required string LaneId { get; set; }
    public DateTime LastUpdateAt { get; set; }
}

public static class FleetCardEventKinds
{
    public const string Queued = "queued";
    public const string Claimed = "claimed";
    public const string PrOpened = "pr-opened";
    public const string PrClosed = "pr-closed";
    public const string Merged = "merged";
    public const string Checks = "checks";
    public const string Commit = "commit";
    public const string Packet = "packet";
    public const string Review = "review";
    public const string Qa = "qa";
    public const string DeployApproved = "deploy-approved";
    public const string Deployed = "deployed";
    public const string Requeued = "requeued";
    public const string LeaseExpired = "lease-expired";
    public const string Cleanup = "cleanup";
    public const string Status = "status";
}
