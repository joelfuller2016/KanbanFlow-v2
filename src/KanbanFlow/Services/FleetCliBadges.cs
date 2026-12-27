namespace KanbanFlow.Services;

/// <summary>
/// Fleet CLI badge decisions. Reachability is never treated as a detected CLI
/// (PR #706). A machine that has not reported any capability yet shows one
/// awaiting-heartbeat indicator instead of three fabricated unknown pills.
/// </summary>
public static class FleetCliBadges
{
    public const string AwaitingHeartbeatLabel = "CLIs: awaiting heartbeat";
    public const string AwaitingHeartbeatTooltip =
        "This PC daemon has not reported detected CLIs yet. Reachability is not treated as an installed CLI.";

    public static bool AwaitingHeartbeat(FleetLiveMachine machine) =>
        machine.Capabilities.Count == 0;

    public static IReadOnlyList<FleetCliCapability> ReportedBadges(FleetLiveMachine machine)
    {
        if (AwaitingHeartbeat(machine)) return [];

        var reported = machine.Capabilities.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        return FleetRouting.KnownClis.Select(cli =>
            reported.TryGetValue(cli, out var capability)
                ? capability
                : new FleetCliCapability(cli, FleetRouting.DisplayName(cli), null, null, false)).ToArray();
    }

    public static bool IsUnknown(FleetCliCapability cli) =>
        string.Equals(cli.Status, "unknown", StringComparison.OrdinalIgnoreCase);

    public static string BadgeClass(FleetCliCapability cli) =>
        IsUnknown(cli) ? "cli-unknown" : cli.Available ? "cli-on" : "cli-off";

    public static string BadgeStatus(FleetCliCapability cli) =>
        cli.Status ?? (cli.Available ? "available" : "unavailable");

    public static string BadgeSuffix(FleetCliCapability cli) =>
        IsUnknown(cli) ? " · unknown" : cli.Available ? "" : " · off";
}
