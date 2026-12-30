using KanbanFlow.Models;

namespace KanbanFlow.Services;

public enum FleetLaneLight
{
    Running,
    Late,
    Offline
}

public sealed record FleetLaneRow(
    string Key,
    string LaneName,
    string SlotId,
    string? Engine,
    string EngineColor,
    string? CardStage,
    int? PullNumber,
    string? PullUrl,
    string? Branch,
    int? TaskId,
    string? TaskTitle,
    bool CardUnknown,
    bool SharedCard,
    FleetLaneLight Light,
    string Status,
    DateTime? StartedAt);

public sealed record FleetLanePc(
    string Key,
    string Name,
    bool Online,
    int UnmatchedProcesses,
    IReadOnlyList<FleetLaneRow> Rows);

/// <summary>Builds one tile per PC with one row per lane. A shared card never merges rows.</summary>
public static class FleetLaneRows
{
    public static IReadOnlyList<FleetLanePc> Build(FleetBoardInput input, IReadOnlyList<FleetBoardBot> bots, IReadOnlyList<FleetBoardTile> tiles)
    {
        var pcs = input.Machines.Where(m => !m.IsVm)
            .OrderByDescending(StationLogic.Ready)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(machine =>
            {
                var online = StationLogic.Ready(machine);
                var rows = input.LaneReports.For(machine)
                    .Select(report => FromReport(input, machine, report, online, bots))
                    .Concat(bots.Where(bot => IsOlderSenderLane(input, machine, bot))
                        // One slot runs one lane, so of two leases on it the newest is the row.
                        .GroupBy(bot => input.LaneReports.SlotOf(bot.MachineId, bot.LaneId), StringComparer.OrdinalIgnoreCase)
                        .Select(slot => slot.OrderByDescending(bot => bot.StartedAt).ThenByDescending(bot => bot.TaskId).First())
                        .Select(bot => FromBot(input, bot, bots, tiles)))
                    .OrderBy(row => row.LaneName, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var processes = (machine.ClaudeRuns ?? 0) + (machine.CodexRuns ?? 0);
                return new FleetLanePc(machine.Key, machine.Name, online,
                    // A late row may have ended, so only a running one accounts for a process.
                    online ? Math.Max(0, processes - rows.Count(row => row.Light == FleetLaneLight.Running) - input.LaneReports.WorkElsewhere(machine)) : 0, rows);
            })
            .ToArray();

        // Late rows may already have finished, so only running lanes share a card, and each of them says so.
        var live = pcs.SelectMany(pc => pc.Rows)
            .Where(row => row.TaskId is not null && row.Light == FleetLaneLight.Running)
            .ToArray();
        return pcs.Select(pc => pc with
        {
            Rows = pc.Rows.Select(row => row with
            {
                SharedCard = row.Light == FleetLaneLight.Running && row.TaskId is int id && live.Any(other => other.TaskId == id && other.Key != row.Key)
            }).ToArray()
        }).ToArray();
    }

    private static FleetLaneRow FromReport(
        FleetBoardInput input, TeamMachine machine, FleetLaneReport report, bool online, IReadOnlyList<FleetBoardBot> bots)
    {
        // A renewed lease or a working inventory lane also shows that the lane runs, and the live strip counts it.
        var slot = input.LaneReports.SlotOf(report.MachineId, report.SlotId);
        var fresh = FleetLaneReportSet.IsFresh(report, input.UtcNow)
            || bots.Any(bot => FleetBoardComposer.IsRunningBot(bot) && !bot.Quiet
                && StationLogic.Same(input.LaneReports.SlotOf(bot.MachineId, bot.LaneId), slot));
        var (light, status) = !online ? (FleetLaneLight.Offline, "PC offline")
            : !fresh ? (FleetLaneLight.Late,
                $"No report for {FleetBoardComposer.CompactElapsed(report.CapturedAt, input.UtcNow)}")
            : (FleetLaneLight.Running, report.SlowNote is null ? "Running" : "Running longer than usual");
        return Row(input, machine.Key + "/" + report.SlotId, report.LaneName, report.SlotId, report.Engine,
            report.PullNumber, report.PullUrl, report.PullUrls, report.Branch, report.TaskId, light, status, report.StartedAt)
            with { CardUnknown = !report.CardKnown };
    }

    private static FleetLaneRow FromBot(
        FleetBoardInput input, FleetBoardBot bot, IReadOnlyList<FleetBoardBot> bots, IReadOnlyList<FleetBoardTile> tiles)
    {
        var work = FleetBoardComposer.LaneIdentity(input, bot, bots, tiles);
        return Row(input, bot.Key, bot.LaneId, bot.LaneId, LeaseEngine(input, bot),
            work.PullNumber, work.PullUrl, work.PullUrls, work.Branch, bot.TaskId,
            bot.Quiet ? FleetLaneLight.Late : FleetLaneLight.Running, bot.Quiet ? "Quiet" : "Running", bot.StartedAt)
            // Only the lane itself can say that it has no card. Without that the card is not known.
            with { CardUnknown = bot.TaskId is null && !FleetBoardComposer.SaysNoCard(input, bot.MachineId, bot.LaneId) };
    }

    private static FleetLaneRow Row(
        FleetBoardInput input, string key, string laneName, string slotId, string? engine,
        int? pull, string? pullUrl, IReadOnlyList<string> pullUrls, string? branch, int? taskId, FleetLaneLight light, string status, DateTime? started)
    {
        var task = taskId is int id ? input.Tasks.FirstOrDefault(t => t.Id == id) : null;
        return new(key, FleetText.Repair(laneName)!, slotId, engine, FleetBoardComposer.EngineColor(engine), Stage(task), pull,
            PullUrl(input, pull, taskId, HttpsUrl(pullUrl), pullUrls), FleetText.Repair(branch), taskId, task?.Name, false, false, light, status, started);
    }

    /// <summary>A lane known only from a lease, the PC inventory or one PC heartbeat. A slot made up from a process count is a lane only when a card was assigned to it.</summary>
    private static bool IsOlderSenderLane(FleetBoardInput input, TeamMachine machine, FleetBoardBot bot) =>
        FleetBoardComposer.IsRunningBot(bot)
        && FleetSlotId.SameMachine(bot.MachineId, machine.Key)
        && (!bot.FromProcessCount || bot.TaskId is not null)
        && input.LaneReports.Find(bot.MachineId, bot.LaneId) is null
        && !input.LaneReports.IsAmbiguous(bot.MachineId, bot.LaneId);

    private static string? LeaseEngine(FleetBoardInput input, FleetBoardBot bot)
    {
        var provider = input.Leases.FirstOrDefault(l => l.TaskId == bot.TaskId
            && FleetSlotId.Same(l.MachineId, l.LaneId, bot.MachineId, bot.LaneId))?.Provider;
        return string.IsNullOrWhiteSpace(provider) ? null : provider;
    }

    /// <summary>
    /// The address of the lane's pull request. Numbers repeat across repositories, so a link of the card only counts when
    /// the lane itself gives no address, or gives several and this is one of them.
    /// </summary>
    private static string? PullUrl(FleetBoardInput input, int? pull, int? taskId, string? own, IReadOnlyList<string> stated)
    {
        if (pull is not int number) return null;
        if (own is not null && stated.Count < 2) return own;
        var urls = (taskId is int id ? input.Links.GetValueOrDefault(id) ?? [] : [])
            .Where(l => MirroredDescription.ItemNumberForUrl(l.Url, "pull") == number.ToString())
            .Select(l => l.Url).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(url => stated.Count == 0 || stated.Any(s => url.StartsWith(s, StringComparison.OrdinalIgnoreCase))).ToArray();
        return urls.Length == 1 ? HttpsUrl(urls[0]) : null;
    }

    private static string? HttpsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? url : null;

    private static string? Stage(TaskItem? task) => task?.Status switch
    {
        null => null,
        WorkStatus.InProgress => "In progress",
        WorkStatus.Todo => "To do",
        var status => status.ToString()
    };
}
