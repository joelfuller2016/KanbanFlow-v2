using System.Text.RegularExpressions;

namespace KanbanFlow.Services;

/// <summary>What one lane said about itself in its latest work preview.</summary>
public sealed record FleetLaneReport(
    string MachineId,
    string SlotId,
    string LaneName,
    string? Engine,
    int? PullNumber,
    string? Branch,
    int? TaskId,
    string? SlowNote,
    DateTime? StartedAt,
    DateTime CapturedAt);

/// <summary>
/// Reads lane identity from stored work previews. The first terminal line is
/// "lane | engine | PR #n | branch | card #id" (or "no linked card"), optionally followed by a "SLOW: ..." part.
/// Previews without that header, or the matching "lane PR #n" summary, are not lane reports.
/// </summary>
public sealed partial class FleetLaneReportSet
{
    /// <summary>A lane that has not reported for this long leaves the lane rows.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    public static readonly FleetLaneReportSet Empty = new([], []);

    private readonly HashSet<string> replacedSlots;

    private FleetLaneReportSet(IReadOnlyList<FleetLaneReport> current, HashSet<string> replacedSlots)
    {
        Current = current;
        this.replacedSlots = replacedSlots;
    }

    public IReadOnlyList<FleetLaneReport> Current { get; }

    public static FleetLaneReportSet From(IReadOnlyList<FleetWorkPreviewView> previews, DateTime utcNow)
    {
        var current = new List<FleetLaneReport>();
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A lane can move between slots, and the old slot keeps its last preview. Only the newest one is the lane.
        foreach (var lane in previews.Select(Parse).OfType<FleetLaneReport>()
                     .GroupBy(r => SlotKey(r.MachineId, r.LaneName), StringComparer.OrdinalIgnoreCase))
        {
            var ordered = lane.OrderByDescending(r => r.CapturedAt).ToArray();
            foreach (var old in ordered.Skip(1))
                replaced.Add(SlotKey(old.MachineId, old.SlotId));
            var age = utcNow - ordered[0].CapturedAt;
            if (age <= KeepFor && age >= -ClockSkew)
                current.Add(ordered[0]);
        }
        return new(current, replaced);
    }

    public static bool IsFresh(FleetLaneReport report, DateTime utcNow) =>
        utcNow - report.CapturedAt <= FleetBoardComposer.QuietAfter;

    public FleetLaneReport? Find(string? machineId, string? slotId) =>
        machineId is null || slotId is null
            ? null
            : Current.FirstOrDefault(r => SameSlot(r, machineId, slotId));

    public IEnumerable<FleetLaneReport> For(TeamMachine machine) =>
        Current.Where(r => StationLogic.Same(MachineName(r.MachineId), machine.Name));

    public bool Replaced(string machineId, string slotId) => replacedSlots.Contains(SlotKey(machineId, slotId));

    public static FleetLaneReport? Parse(FleetWorkPreviewView preview)
    {
        var captured = DateTime.SpecifyKind(preview.CapturedAt, DateTimeKind.Utc);
        var lines = (preview.TerminalTail ?? "").Split('\n', 4);
        var parts = lines[0].Split(" | ").Select(p => p.Trim()).ToArray();
        if (parts.Length >= 4 && IsWord(parts[0]) && IsWord(parts[1])
            && parts[2].StartsWith("PR #", StringComparison.OrdinalIgnoreCase))
        {
            // The header is the lane's own statement, so "no linked card" beats a card id left on the stored row.
            var card = parts.Skip(3).Select(p => CardPart().Match(p)).FirstOrDefault(m => m.Success);
            var noCard = parts.Skip(3).Any(p => p.Equals("no linked card", StringComparison.OrdinalIgnoreCase));
            var slow = parts.Skip(3).FirstOrDefault(p => p.StartsWith("SLOW:", StringComparison.OrdinalIgnoreCase));
            var branch = parts[3];
            if (branch.Length == 0 || branch == slow || CardPart().IsMatch(branch)
                || branch.Equals("no linked card", StringComparison.OrdinalIgnoreCase))
                branch = null;
            return new(preview.MachineId, preview.LaneId, parts[0], EngineName(parts[1]), Number(parts[2][4..]),
                branch, noCard ? null : card is null ? preview.TaskId : Number(card.Groups[1].Value),
                slow, StartedAt(slow, lines, captured), captured);
        }

        // A long tail can be cut from the front, which loses the header. The summary still names the lane and PR.
        var summary = SummaryLine().Match(preview.SummaryText?.Trim() ?? "");
        return summary.Success
            ? new(preview.MachineId, preview.LaneId, summary.Groups[1].Value, null, Number(summary.Groups[2].Value),
                null, preview.TaskId, null, null, captured)
            : null;
    }

    private static DateTime? StartedAt(string? slow, string[] lines, DateTime captured)
    {
        // Only the lines the reporter writes itself are read; later lines are the lane's own output.
        foreach (var text in lines.Skip(1).Take(2).Where(l => l.StartsWith("started ", StringComparison.Ordinal))
                     .Append(slow ?? ""))
        {
            var match = RunningMinutes().Match(text);
            if (match.Success && Number(match.Groups[1].Value) is int minutes && minutes < 60 * 24 * 365)
                return captured.AddMinutes(-minutes);
        }
        return null;
    }

    private static bool SameSlot(FleetLaneReport report, string machineId, string slotId) =>
        StationLogic.Same(report.SlotId, slotId)
        && StationLogic.Same(MachineName(report.MachineId), MachineName(machineId));

    private static string SlotKey(string machineId, string slotId) => MachineName(machineId) + "/" + slotId;

    private static string MachineName(string machineId) => FleetBoardComposer.MachineNameFrom(machineId) ?? machineId;

    private static string EngineName(string value) => value.ToLowerInvariant() switch
    {
        "claude" => "Claude",
        "codex" => "Codex",
        "grok" => "Grok",
        _ => value
    };

    private static bool IsWord(string value) => value.Length is > 0 and <= 128 && !value.Any(char.IsWhiteSpace);

    private static int? Number(string text) => int.TryParse(text, out var number) && number > 0 ? number : null;

    [GeneratedRegex(@"\Acard #([0-9]+)\z", RegexOptions.IgnoreCase)]
    private static partial Regex CardPart();

    [GeneratedRegex(@"\A(\S+) PR #([0-9]*)\z")]
    private static partial Regex SummaryLine();

    [GeneratedRegex(@"\brunning ([0-9]+) min\b")]
    private static partial Regex RunningMinutes();
}
