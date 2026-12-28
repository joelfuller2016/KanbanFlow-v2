namespace KanbanFlow.Services;

public static class StationLogic
{
    public static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // A conservative planning estimate, not the number of enrolled GSD helpers.
    // Reserve 4 GiB of RAM and 10 GiB on disk. Reuse only confirmed current GSD
    // turns on this PC. Other programs are already reflected in free resources.
    public static int? Estimate(TeamMachine m, int working)
    {
        if (m.IsVm || m.Reachable != true || m.Cores is not > 0 || m.Threads is not > 0 ||
            m.RamGb is not > 0 || m.FreeGb is not >= 0 || m.DiskGb is not >= 0 ||
            m.FreeGb > m.RamGb || !double.IsFinite(m.RamGb.Value) || !double.IsFinite(m.DiskGb.Value))
            return null;

        int Units(double available, int reserve, int perSlot) =>
            (int)Math.Clamp(Math.Floor((available - reserve) / perSlot), 0, 32);
        var cpu = Math.Min(m.Cores.Value, m.Threads.Value / 2);
        var extra = Math.Min(Units(m.FreeGb.Value, 4, 4), Units(m.DiskGb.Value, 10, 5));
        return Math.Min(Math.Min(cpu, Units(m.RamGb.Value, 4, 4)), Math.Clamp(working, 0, 32) + extra);
    }

    public static string? ObservedKey(string? name, IReadOnlyList<TeamMachine> inventory, StationPlan plan)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string? key = null;
        foreach (var m in inventory)
        {
            var alias = plan.Configs.GetValueOrDefault(m.Key)?.Alias;
            // Azure resource names do not inherently identify GSD computers.
            if ((m.IsVm || !Same(m.Name, name)) && !Same(alias, name)) continue;
            if (key != null) return null;
            key = m.Key;
        }
        return key;
    }

    public static bool Failed(TeamTicketInfo? info) =>
        info?.State is "blocked" or "failed" or "expired" or "interrupted" or "stopped";

    public static bool Ready(TeamMachine m) => m.IsVm
        ? m.Power == "running"
        : m.Reachable == true || (m.FromHeartbeat && m.Reachable != false);
    public static bool Down(TeamMachine m) => m.IsVm
        ? m.Power is "stopped" or "deallocated" or "hibernated" : m.Reachable == false;

    public static bool NewMeasurement(DateTimeOffset start, DateTimeOffset? priorMark,
        DateTimeOffset? priorSample, DateTimeOffset? nextMark, DateTimeOffset? nextSample) =>
        nextMark is { } mark && nextSample is { } at && at >= start
        && mark.ToUnixTimeSeconds() >= start.ToUnixTimeSeconds()
        && (priorMark == null || mark > priorMark) && at >= mark
        && (priorSample == null || at > priorSample);
}
