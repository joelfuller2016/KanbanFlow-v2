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
    public static IReadOnlyList<FleetLanePc> Build(FleetBoardInput input, IReadOnlyList<FleetBoardBot> bots)
    {
        var pcs = input.Machines.Where(m => !m.IsVm)
            .OrderByDescending(StationLogic.Ready)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(machine =>
            {
                var online = StationLogic.Ready(machine);
                var rows = input.LaneReports.For(machine)
                    .Select(report => FromReport(input, machine, report, online))
                    .Concat(bots.Where(bot => IsOlderSenderLane(input, machine, bot))
                        .Select(bot => FromBot(input, bot)))
                    .OrderBy(row => row.LaneName, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var processes = (machine.ClaudeRuns ?? 0) + (machine.CodexRuns ?? 0);
                return new FleetLanePc(machine.Key, machine.Name, online,
                    online ? Math.Max(0, processes - rows.Length) : 0, rows);
            })
            .ToArray();

        // Late rows may already have finished, so they do not make another lane's card "shared".
        var live = pcs.SelectMany(pc => pc.Rows)
            .Where(row => row.TaskId is not null && row.Light == FleetLaneLight.Running)
            .ToArray();
        return pcs.Select(pc => pc with
        {
            Rows = pc.Rows.Select(row => row with
            {
                SharedCard = row.TaskId is int id && live.Any(other => other.TaskId == id && other.Key != row.Key)
            }).ToArray()
        }).ToArray();
    }

    private static FleetLaneRow FromReport(
        FleetBoardInput input, TeamMachine machine, FleetLaneReport report, bool online)
    {
        var fresh = FleetLaneReportSet.IsFresh(report, input.UtcNow);
        var engine = report.Engine ?? LeaseEngine(input, report.MachineId, report.SlotId);
        var (light, status) = !online ? (FleetLaneLight.Offline, "PC offline")
            : !fresh ? (FleetLaneLight.Late,
                $"No report for {FleetBoardComposer.CompactElapsed(report.CapturedAt, input.UtcNow)}")
            : (FleetLaneLight.Running, report.SlowNote is null ? "Running" : "Running longer than usual");
        return Row(input, machine.Key + "/" + report.SlotId, report.LaneName, report.SlotId, engine,
            report.PullNumber, null, report.Branch, report.TaskId, light, status, report.StartedAt);
    }

    private static FleetLaneRow FromBot(FleetBoardInput input, FleetBoardBot bot)
    {
        var preview = input.Previews.FirstOrDefault(p =>
            StationLogic.Same(p.MachineId, bot.MachineId) && StationLogic.Same(p.LaneId, bot.LaneId));
        var work = FleetBoardComposer.IdentityOf(bot, null, preview, useHeartbeatBranch: false);
        return Row(input, bot.Key, bot.LaneId, bot.LaneId, LeaseEngine(input, bot.MachineId, bot.LaneId),
            work.PullNumber, work.PullUrl, work.Branch, bot.TaskId,
            bot.Quiet ? FleetLaneLight.Late : FleetLaneLight.Running, bot.Quiet ? "Quiet" : "Running", bot.StartedAt);
    }

    private static FleetLaneRow Row(
        FleetBoardInput input, string key, string laneName, string slotId, string? engine,
        int? pull, string? pullUrl, string? branch, int? taskId, FleetLaneLight light, string status, DateTime? started)
    {
        var task = taskId is int id ? input.Tasks.FirstOrDefault(t => t.Id == id) : null;
        return new(key, laneName, slotId, engine, FleetBoardComposer.EngineColor(engine), Stage(task), pull,
            HttpsUrl(pullUrl) ?? PullUrl(input, pull, taskId), branch, taskId, task?.Name, false, light, status, started);
    }

    /// <summary>A lane known only from a lease, the PC inventory or one PC heartbeat. Slots made up from process counts are not lanes.</summary>
    private static bool IsOlderSenderLane(FleetBoardInput input, TeamMachine machine, FleetBoardBot bot) =>
        FleetBoardComposer.IsRunningBot(bot)
        && (StationLogic.Same(bot.MachineId, machine.Key) || StationLogic.Same(bot.MachineName, machine.Name))
        && (!bot.FromProcessCount || bot.TaskId is int id && machine.CurrentCardId == id)
        && input.LaneReports.Find(bot.MachineId, bot.LaneId) is null
        && !input.LaneReports.Replaced(bot.MachineId, bot.LaneId);

    private static string? LeaseEngine(FleetBoardInput input, string machineId, string slotId)
    {
        var provider = input.Leases.FirstOrDefault(l =>
            StationLogic.Same(l.MachineId, machineId) && StationLogic.Same(l.LaneId, slotId))?.Provider;
        return string.IsNullOrWhiteSpace(provider) ? null : provider;
    }

    private static string? PullUrl(FleetBoardInput input, int? pull, int? taskId)
    {
        if (pull is not int number) return null;
        string[] Urls(IEnumerable<FleetBoardLink> links) => links
            .Where(l => MirroredDescription.ItemNumberForUrl(l.Url, "pull") == number.ToString())
            .Select(l => l.Url).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var own = taskId is int id ? Urls(input.Links.GetValueOrDefault(id) ?? []) : [];
        // Numbers repeat across repositories, so an ambiguous number stays unlinked.
        var urls = own.Length > 0 ? own : Urls(input.Links.Values.SelectMany(l => l));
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
