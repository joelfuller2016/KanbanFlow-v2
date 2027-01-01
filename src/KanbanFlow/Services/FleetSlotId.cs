namespace KanbanFlow.Services;

/// <summary>
/// The one identity of a machine and of a slot on it. Case never matters, and the machine kind always does: a PC and an
/// Azure VM can have the same name. A bare name comes from older text and means a PC. Where a VM of that name exists too,
/// <see cref="FleetLaneReportSet"/> resolves or drops it before it gets here.
/// </summary>
public static class FleetSlotId
{
    /// <summary>"pc:name" or "vm:name" in lower case.</summary>
    public static string Machine(string? machineId)
    {
        var text = (machineId ?? "").Trim().ToLowerInvariant();
        return IsTyped(text) ? text : "pc:" + text;
    }

    public static string Of(string? machineId, string? laneId) => Machine(machineId) + "/" + (laneId ?? "").Trim().ToLowerInvariant();

    public static bool SameMachine(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && Machine(a) == Machine(b);

    public static bool Same(string? machineA, string? laneA, string? machineB, string? laneB) =>
        SameMachine(machineA, machineB) && StationLogic.Same(laneA?.Trim(), laneB?.Trim());

    public static bool IsTyped(string? machineId) => IsVm(machineId)
        || machineId is { Length: > 3 } && machineId.StartsWith("pc:", StringComparison.OrdinalIgnoreCase);

    public static bool IsVm(string? machineId) =>
        machineId is { Length: > 3 } && machineId.StartsWith("vm:", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name without its kind, for text that people read.</summary>
    public static string Name(string machineId) => IsTyped(machineId) ? machineId[3..] : machineId;
}
