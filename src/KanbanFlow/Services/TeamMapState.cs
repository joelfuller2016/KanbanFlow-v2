using System.Collections.Frozen;

namespace KanbanFlow.Services;

public sealed record TeamMapState(
    TeamSnapshot Snapshot,
    IReadOnlySet<int> Flashes,
    IReadOnlySet<string> MachineFlashes)
{
    // A single poll may contain a delayed event and a newer, unrelated claim.
    // Track the event that caused each pulse independently of the ticket summary.
    public IReadOnlySet<string> EventFlashes { get; private init; } = FrozenSet<string>.Empty;

    public static TeamMapState Next(TeamSnapshot? previous, TeamSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);

        var tickets = new HashSet<int>();
        var entries = new HashSet<string>(StringComparer.Ordinal);
        var machines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recentlySeen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var cutoff = current.At.AddSeconds(-30);
        if (previous?.ProjectId == current.ProjectId && previous.At <= current.At)
        {
            if (previous.RecentlySeen is not null)
                foreach (var (id, at) in previous.RecentlySeen)
                    if (at >= cutoff && at <= previous.At) recentlySeen[id] = at;
            foreach (var item in previous.Events)
                if (item.At >= cutoff && item.At <= previous.At) recentlySeen[item.Id] = item.At;
        }
        var seen = recentlySeen.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var item in current.Events)
            if (item.At >= cutoff && item.At <= current.At) recentlySeen[item.Id] = item.At;
        current = current with { RecentlySeen = recentlySeen };

        if (previous is null ||
            previous.ProjectId != current.ProjectId ||
            current.At <= previous.At || current.At - previous.At > TimeSpan.FromSeconds(30))
        {
            return new(current, tickets.ToFrozenSet(), machines.ToFrozenSet(machines.Comparer));
        }

        void Flash(TeamEvent entry, int id)
        {
            tickets.Add(id);
            entries.Add(entry.Id);
        }

        var boardReady = previous.BoardOk && current.BoardOk;
        var activityReady = boardReady && previous.BoardEventsOk && current.BoardEventsOk;
        var runReady = boardReady && previous.RunOk && current.RunOk &&
            !string.IsNullOrWhiteSpace(current.PlanId) &&
            string.Equals(previous.PlanId, current.PlanId, StringComparison.Ordinal) &&
            previous.Attempt == current.Attempt &&
            !IsDraft(previous.RunStatus) &&
            !IsDraft(current.RunStatus);

        foreach (var item in current.Events)
        {
            if (string.IsNullOrWhiteSpace(item.Id) ||
                // Fleet can deliver board entries up to 15 seconds behind the live poll.
                item.At < previous.At.AddSeconds(-18) ||
                item.At > current.At ||
                current.At - item.At > TimeSpan.FromSeconds(30) ||
                !seen.Add(item.Id))
            {
                continue;
            }

            string? machine;
            switch (item.Kind.Trim().ToLowerInvariant())
            {
                case "board" when activityReady:
                    // TeamMapFeed already checked this ID against the project's cards.
                    // A new card may have no GSD route yet. Board activity never lights a PC.
                    if (item.TaskId is > 0 and int cardId) Flash(item, cardId);
                    continue;

                case "job" or "seat" or "check" when runReady:
                    if (IsInactive(item.Stage) || IsInactive(item.State))
                    {
                        continue;
                    }

                    machine = item.Pc;
                    break;

                case "message" when runReady:
                    if (IsInactive(item.Stage) || IsInactive(item.State))
                    {
                        continue;
                    }

                    machine = string.Equals(item.Pc, item.From, StringComparison.OrdinalIgnoreCase) ? item.Pc : null;
                    break;

                default:
                    continue;
            }

            if (current.BoardOk &&
                item.TaskId is > 0 and int taskId &&
                current.Tickets.ContainsKey(taskId))
            {
                Flash(item, taskId);
            }

            if (!string.IsNullOrWhiteSpace(machine) && current.Machines.Any(m => string.Equals(m.Name, machine, StringComparison.OrdinalIgnoreCase)))
            {
                machines.Add(machine.Trim());
            }
        }

        return new(current, tickets.ToFrozenSet(), machines.ToFrozenSet(machines.Comparer))
        {
            EventFlashes = entries.ToFrozenSet(StringComparer.Ordinal)
        };
    }

    public static string FleetUrl(int taskId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(taskId);
        return $"https://toriesdesktop-1.tail85d2f2.ts.net:8445/?project=51&task={taskId}#gsd";
    }

    private static bool IsDraft(string? status) =>
        string.Equals(status?.Trim(), "draft", StringComparison.OrdinalIgnoreCase);

    private static bool IsInactive(string? value) =>
        value?.Trim().ToLowerInvariant() is
            "draft" or "suggestion" or "suggested" or
            "claim" or "claimed" or "assignment" or "assigned" or "metadata";
}
