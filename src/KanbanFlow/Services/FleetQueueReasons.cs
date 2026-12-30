namespace KanbanFlow.Services;

/// <summary>Machine-readable reasons <c>POST /api/fleet/next</c> returns HTTP 204.</summary>
public static class FleetQueueReasons
{
    public const string MachineNotAssigned = "machine-not-assigned";
    public const string QueueEmpty = "queue-empty";
    public const string BuildCapped = "build-capped";
    public const string EngineMismatch = "engine-mismatch";
    public const string RoleMismatch = "role-mismatch";
    public const string NoMatch = "no-match";
    public const string DiskLow = "disk-low";

    public static string ProjectText(
        int assignedMachineCount, int queuedCount, int dispatchedCount,
        bool buildCapped, int inReviewCount, int maxInReview)
    {
        if (assignedMachineCount <= 0)
            return "No PC assigned to this project";
        if (buildCapped)
            return $"Build capped: {inReviewCount} in review / cap {maxInReview}";
        if (queuedCount == 0 && dispatchedCount == 0)
            return "Queue empty";
        if (queuedCount == 0)
            return "No queued cards. Dispatched work is still running.";
        return "Waiting for a matching runner";
    }
}
