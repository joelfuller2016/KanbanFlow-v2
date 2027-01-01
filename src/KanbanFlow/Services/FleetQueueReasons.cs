namespace KanbanFlow.Services;

/// <summary>Dispatch reasons for the project queue summary and runner requests.</summary>
public static class FleetQueueReasons
{
    public const string MachineNotAssigned = "machine-not-assigned";
    public const string QueueEmpty = "queue-empty";
    public const string BuildCapped = "build-capped";
    public const string EngineMismatch = "engine-mismatch";
    public const string RoleMismatch = "role-mismatch";
    public const string NoMatch = "no-match";
    public const string DiskLow = "disk-low";
    public const string NoOnlineLane = "no-online-lane";
    public const string LanesBusy = "lanes-busy";

    internal static string WaitingForRunner(FleetWorkQueueItemView item)
    {
        var target = string.Join(" / ", new[] { item.TargetMachineId, item.TargetEngine, item.TargetLaneId }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        var runner = target.Length == 0 ? $"{item.Role} runner" : $"{item.Role} runner ({target})";
        return $"Card #{item.TaskId} is waiting for a {runner} to request {item.Stage} work.";
    }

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
