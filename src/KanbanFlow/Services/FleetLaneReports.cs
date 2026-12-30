using System.Text.RegularExpressions;

namespace KanbanFlow.Services;

/// <summary>What one lane said about itself in its latest work preview.</summary>
/// <param name="ProjectId">The project named by the reporter, when it names one.</param>
/// <param name="HasHeader">False when the header was cut off, so the card, engine and branch are unknown.</param>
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
    DateTime CapturedAt,
    int? ProjectId = null,
    bool HasHeader = true);

/// <summary>A current lane report and the project it belongs to, or null when nothing identifies one.</summary>
public sealed record FleetPlacedLane(FleetLaneReport Report, int? ProjectId);

/// <summary>
/// Reads lane identity from stored work previews and settles it against leases and heartbeats, so the rows, tiles,
/// live strip and counts all use one answer. The first terminal line is
/// "lane [| project n] | engine | PR #n | branch | card #id" (or "no linked card"), optionally followed by "SLOW: ...".
/// "PR #n" may be left out only when the project is given.
/// </summary>
public sealed partial class FleetLaneReportSet
{
    /// <summary>A lane that has not reported for this long leaves the lane rows.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    public static readonly FleetLaneReportSet Empty = new([], [], new(StringComparer.OrdinalIgnoreCase));

    private readonly IReadOnlyList<FleetLaneReport> elsewhere;
    private readonly HashSet<string> replacedSlots;
    private readonly Dictionary<string, int> workElsewhere = new(StringComparer.OrdinalIgnoreCase);

    private FleetLaneReportSet(
        IReadOnlyList<FleetLaneReport> current, IReadOnlyList<FleetLaneReport> elsewhere, HashSet<string> replacedSlots)
    {
        Current = current;
        this.elsewhere = elsewhere;
        this.replacedSlots = replacedSlots;
    }

    /// <summary>Current lanes that belong to the displayed project.</summary>
    public IReadOnlyList<FleetLaneReport> Current { get; }

    /// <summary>Limits the input to the displayed project and drops evidence that newer evidence replaced.</summary>
    public static FleetBoardInput Apply(FleetBoardInput input)
    {
        var projectId = input.Project.Id;
        var tasks = input.Tasks.Select(t => t.Id).ToHashSet();
        int? CardProject(int id) => tasks.Contains(id) ? projectId
            : input.CardProjects.TryGetValue(id, out var owner) ? owner : null;

        var settled = Settle(input.Previews, input.Leases, input.Machines, CardProject, input.MachineProjects, input.UtcNow);
        var all = settled.Lanes.Select(l => l.Report).ToArray();
        var mine = settled.Lanes.Where(l => l.ProjectId == projectId).Select(l => l.Report).ToArray();
        var leases = settled.Leases.Where(l => l.ProjectId == projectId || tasks.Contains(l.TaskId)).ToArray();
        var set = new FleetLaneReportSet(
            mine, settled.Lanes.Where(l => l.ProjectId != projectId).Select(l => l.Report).ToArray(), settled.ReplacedSlots);
        return input with
        {
            LaneReports = set,
            Leases = leases,
            Previews = settled.Previews.Where(p => p.ProjectId == projectId).Select(p => p.Preview).ToArray(),
            Machines = input.Machines.Select(m => m.IsVm ? m : ScopeMachine(m, set, all, settled.Leases, leases)).ToArray()
        };

        TeamMachine ScopeMachine(
            TeamMachine machine, FleetLaneReportSet reports, FleetLaneReport[] every,
            IReadOnlyList<FleetTaskLeaseView> allLeases, FleetTaskLeaseView[] ownLeases)
        {
            var foreignCard = machine.CurrentCardId is int card && CardProject(card) is int owner && owner != projectId;
            var foreignLeases = allLeases.Except(ownLeases).Where(l => SameMachine(l.MachineId, machine.Name)).ToArray();
            var local = every.Where(r => SameMachine(r.MachineId, machine.Name)).ToArray();
            var scoped = machine with
            {
                Lanes = machine.Lanes.Where(lane =>
                    !reports.elsewhere.Any(r => IsLane(r, machine.Name, lane.Name))
                    && !reports.Replaced(machine.Name, lane.Name)
                    && !foreignLeases.Any(l => StationLogic.Same(l.LaneId, lane.Name)
                        && !ownLeases.Any(own => SameMachine(own.MachineId, machine.Name) && StationLogic.Same(own.LaneId, lane.Name)))
                    && !(foreignCard && StationLogic.Same(machine.WorktreeBranch, lane.Name))).ToArray()
            };
            reports.workElsewhere[machine.Name] = foreignLeases.Length
                + (foreignCard && foreignLeases.All(l => l.TaskId != machine.CurrentCardId) ? 1 : 0);
            return !foreignCard && (local.Length == 0 || NamesAnotherLane(machine, local))
                ? scoped
                : scoped with { CurrentCardId = null, WorktreeBranch = null, EngineStatus = null };
        }
    }

    /// <summary>
    /// A PC keeps one heartbeat, so lanes overwrite each other's. Beside lane reports it is used only when it
    /// names a lane that none of those reports describe.
    /// </summary>
    private static bool NamesAnotherLane(TeamMachine machine, FleetLaneReport[] reports)
    {
        var name = machine.WorktreeBranch;
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (reports.Any(r => IsLane(r, machine.Name, name) || StationLogic.Same(r.Branch, name))) return false;
        return machine.Lanes.Any(l => StationLogic.Same(l.Name, name))
            || !name.Contains('/') && reports.All(r => r.HasHeader);
    }

    /// <summary>Every current lane with its project, for views that cover the whole fleet.</summary>
    public static IReadOnlyList<FleetPlacedLane> Place(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow) =>
        Settle(previews, leases, [], id => cardProjects.TryGetValue(id, out var owner) ? owner : null,
            machineProjects, utcNow).Lanes;

    /// <summary>The previews that may be shown on one project's board.</summary>
    public static IReadOnlyList<FleetWorkPreviewView> PreviewsFor(
        int projectId, IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow) =>
        Settle(previews, leases, [], id => cardProjects.TryGetValue(id, out var owner) ? owner : null, machineProjects, utcNow)
            .Previews.Where(p => p.ProjectId == projectId).Select(p => p.Preview).ToArray();

    private sealed record Settled(
        IReadOnlyList<FleetPlacedLane> Lanes,
        IReadOnlyList<(FleetWorkPreviewView Preview, int? ProjectId)> Previews,
        IReadOnlyList<FleetTaskLeaseView> Leases,
        HashSet<string> ReplacedSlots);

    private static Settled Settle(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyList<TeamMachine> machines, Func<int, int?> cardProject,
        IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow)
    {
        var read = previews.Select(p => (Preview: p, Report: Parse(p))).ToArray();
        // A lane can move between slots, and the old slot keeps its last preview. Only the newest one is the lane.
        var newest = read.Where(e => e.Report is not null).Select(e => e.Report!)
            .GroupBy(LaneKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(r => r.CapturedAt)!, StringComparer.OrdinalIgnoreCase);
        bool Moved(FleetLaneReport report) => !ReferenceEquals(newest[LaneKey(report)], report);
        bool InWindow(FleetLaneReport report) =>
            utcNow - report.CapturedAt <= KeepFor && utcNow - report.CapturedAt >= -ClockSkew;

        var kept = read
            .Where(e => !StartedLater(e.Preview, e.Report, e.Report is not null && Moved(e.Report), leases, machines, utcNow))
            .ToArray();
        var current = kept.Where(e => e.Report is not null && !Moved(e.Report) && InWindow(e.Report))
            .Select(e => WithLease(e.Report!, leases, utcNow)).ToArray();

        // The slot a lane left is only blocked while that lane still reports from its new slot.
        var left = kept.Where(e => e.Report is not null && Moved(e.Report) && InWindow(newest[LaneKey(e.Report)]))
            .Select(e => (Old: e.Report!, New: newest[LaneKey(e.Report!)])).ToArray();
        var liveLeases = leases.Where(lease =>
            !left.Any(m => InSlot(m.Old, lease.MachineId, lease.LaneId) && Utc(lease.AcquiredAt) <= m.New.CapturedAt)
            // What is left here is older than the report, so the lane has since moved on to another card.
            && !(Pick(current, lease.MachineId, lease.LaneId)?.TaskId is int card && card != lease.TaskId)).ToArray();
        var replaced = left.Select(m => SlotKey(m.Old.MachineId, m.Old.SlotId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        replaced.ExceptWith(liveLeases.Select(l => SlotKey(l.MachineId, l.LaneId)));

        int? ProjectOf(string machineId, string slotId, int? card, int? stated) =>
            (card is int id ? cardProject(id) : null)
            ?? stated
            ?? NewestLease(liveLeases, l => SameMachine(l.MachineId, machineId) && StationLogic.Same(l.LaneId, slotId))?.ProjectId
            ?? (machineProjects.TryGetValue(MachineName(machineId), out var only) ? only : null);

        return new(
            current.Select(r => new FleetPlacedLane(r, ProjectOf(r.MachineId, r.SlotId, r.TaskId, r.ProjectId))).ToArray(),
            kept.Where(e => e.Report is null || !Moved(e.Report)).Select(e => (e.Preview, ProjectOf(
                e.Preview.MachineId, e.Preview.LaneId,
                CardOf(e.Preview, e.Report), e.Report?.ProjectId))).ToArray(),
            liveLeases,
            replaced);
    }

    /// <summary>The card a preview is about. Without a lane report, a card named in its text counts too.</summary>
    internal static int? CardOf(FleetWorkPreviewView preview, FleetLaneReport? report) =>
        report is null ? preview.TaskId ?? FleetBoardComposer.CardInText(preview) : report.TaskId;

    /// <summary>True when the slot was given to different work after this preview was captured.</summary>
    private static bool StartedLater(
        FleetWorkPreviewView preview, FleetLaneReport? report, bool moved,
        IReadOnlyList<FleetTaskLeaseView> leases, IReadOnlyList<TeamMachine> machines, DateTime utcNow)
    {
        var captured = Utc(preview.CapturedAt);
        var card = CardOf(preview, report);
        var late = utcNow - captured > FleetBoardComposer.QuietAfter;
        bool Here(string machineId, string laneId) => SameMachine(machineId, preview.MachineId)
            && (StationLogic.Same(laneId, preview.LaneId) || report is not null && !moved && StationLogic.Same(laneId, report.LaneName));

        if (NewestLease(leases, l => Here(l.MachineId, l.LaneId) && Utc(l.ExpiresAt) > utcNow) is { } lease)
        {
            var otherEngine = report?.Engine is string engine && !string.IsNullOrWhiteSpace(lease.Provider)
                && !StationLogic.Same(engine, lease.Provider);
            if (Utc(lease.AcquiredAt) > captured && (lease.TaskId != card || otherEngine)) return true;
            if (late && card is not null && lease.TaskId != card && FleetBoardComposer.IsActiveLease(lease, utcNow)) return true;
        }

        // A heartbeat has no start time, so it only replaces a report that already went quiet or moved away.
        return report is not null && (late || moved) && machines.Any(m => !m.IsVm
            && m.CurrentCardId is int beat && beat != card
            && m.SampleAt is DateTimeOffset at && at.UtcDateTime > captured
            && utcNow - at.UtcDateTime <= FleetBoardComposer.QuietAfter
            && m.WorktreeBranch is string lane && Here(m.Name, lane));
    }

    /// <summary>A live claim on the slot fills in a card or engine the report does not give.</summary>
    private static FleetLaneReport WithLease(
        FleetLaneReport report, IReadOnlyList<FleetTaskLeaseView> leases, DateTime utcNow)
    {
        if (report is { TaskId: not null, Engine: not null }) return report;
        var lease = NewestLease(leases, l => IsLane(report, l.MachineId, l.LaneId) && FleetBoardComposer.IsActiveLease(l, utcNow));
        if (lease is null || report.TaskId is int card && card != lease.TaskId) return report;
        return report with
        {
            TaskId = lease.TaskId,
            Engine = report.Engine ?? (string.IsNullOrWhiteSpace(lease.Provider) ? null : lease.Provider)
        };
    }

    private static FleetTaskLeaseView? NewestLease(
        IEnumerable<FleetTaskLeaseView> leases, Func<FleetTaskLeaseView, bool> match) =>
        leases.Where(match).OrderByDescending(l => l.AcquiredAt).ThenByDescending(l => l.TaskId).FirstOrDefault();

    public static bool IsFresh(FleetLaneReport report, DateTime utcNow) =>
        utcNow - report.CapturedAt <= FleetBoardComposer.QuietAfter;

    /// <summary>Finds a lane by slot, or by the name it reports, which is what PC inventories list.</summary>
    public FleetLaneReport? Find(string? machineId, string? laneId) => Pick(Current, machineId, laneId);

    public IEnumerable<FleetLaneReport> For(TeamMachine machine) =>
        Current.Where(r => SameMachine(r.MachineId, machine.Name));

    /// <summary>True when lanes of any project report from this PC, so process counts are not turned into lanes.</summary>
    public bool Reports(TeamMachine machine) =>
        Current.Concat(elsewhere).Any(r => SameMachine(r.MachineId, machine.Name));

    /// <summary>Known runs on this PC that belong to other projects. Process counts include them.</summary>
    public int WorkElsewhere(TeamMachine machine) => workElsewhere.GetValueOrDefault(machine.Name);

    /// <summary>PCs assigned to exactly one project, which places their lanes when the lane names no card or project.</summary>
    public static IReadOnlyDictionary<string, int> SingleProjectMachines(
        IEnumerable<(string MachineId, int ProjectId)> enabledAssignments) =>
        enabledAssignments.GroupBy(a => MachineName(a.MachineId), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(a => a.ProjectId).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().ProjectId, StringComparer.OrdinalIgnoreCase);

    private bool Replaced(string machineId, string slotId) => replacedSlots.Contains(SlotKey(machineId, slotId));

    /// <summary>One key per physical lane, however the machine and lane were named.</summary>
    public string SlotOf(string machineId, string laneId) =>
        SlotKey(machineId, Find(machineId, laneId)?.SlotId ?? laneId);

    public static FleetLaneReport? Parse(FleetWorkPreviewView preview)
    {
        var captured = Utc(preview.CapturedAt);
        // A long tail can be cut from the front, which loses the header. The summary still names the lane and PR.
        var match = SummaryLine().Match(preview.SummaryText?.Trim() ?? "");
        var summary = match.Success && (match.Groups["project"].Success || match.Groups["pull"].Success)
            ? new FleetLaneReport(preview.MachineId, preview.LaneId, match.Groups["lane"].Value, null,
                Number(match.Groups["pull"].Value), null, null, null, null, captured,
                Number(match.Groups["project"].Value), HasHeader: false)
            : null;
        var header = ParseHeader(preview, captured);
        // A header for another lane is this lane's own output, left first by a cut tail.
        return header is null || summary is not null && !StationLogic.Same(summary.LaneName, header.LaneName)
            ? summary
            : header with { ProjectId = header.ProjectId ?? summary?.ProjectId };
    }

    private static FleetLaneReport? ParseHeader(FleetWorkPreviewView preview, DateTime captured)
    {
        var lines = (preview.TerminalTail ?? "").Split('\n', 4);
        var parts = lines[0].Split(" | ").Select(p => p.Trim()).ToArray();
        var project = parts.Length > 1 ? ProjectPart().Match(parts[1]) : Match.Empty;
        var engineAt = project.Success ? 2 : 1;
        if (parts.Length < engineAt + 2 || !IsWord(parts[0]) || !IsWord(parts[engineAt])) return null;

        var rest = parts[(engineAt + 1)..];
        var pull = PullPart().Match(rest[0]);
        if (!pull.Success && (!project.Success || rest[0].StartsWith("PR #", StringComparison.OrdinalIgnoreCase))) return null;
        if (pull.Success) rest = rest[1..];

        var card = rest.Select(p => CardPart().Match(p)).FirstOrDefault(m => m.Success);
        if (card is null) return null;
        var slow = rest.FirstOrDefault(p => p.StartsWith("SLOW:", StringComparison.OrdinalIgnoreCase));
        var branch = rest[0].Length == 0 || CardPart().IsMatch(rest[0]) ? null : rest[0];
        return new(preview.MachineId, preview.LaneId, parts[0], EngineName(parts[engineAt]), Number(pull.Groups[1].Value),
            branch, Number(card.Groups[1].Value), slow, StartedAt(slow, lines, captured), captured,
            Number(project.Groups[1].Value));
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

    private static FleetLaneReport? Pick(IReadOnlyList<FleetLaneReport> reports, string? machineId, string? laneId) =>
        machineId is null || laneId is null
            ? null
            : reports.FirstOrDefault(r => InSlot(r, machineId, laneId))
                ?? reports.FirstOrDefault(r => IsLane(r, machineId, laneId));

    private static bool InSlot(FleetLaneReport report, string machineId, string slotId) =>
        StationLogic.Same(report.SlotId, slotId) && SameMachine(report.MachineId, machineId);

    private static bool IsLane(FleetLaneReport report, string machineId, string laneId) =>
        InSlot(report, machineId, laneId)
        || StationLogic.Same(report.LaneName, laneId) && SameMachine(report.MachineId, machineId);

    private static bool SameMachine(string a, string b) => StationLogic.Same(MachineName(a), MachineName(b));

    private static string LaneKey(FleetLaneReport report) =>
        SlotKey(report.MachineId, report.ProjectId + "/" + report.LaneName);

    private static string SlotKey(string machineId, string slotId) => MachineName(machineId) + "/" + slotId;

    private static string MachineName(string machineId) => FleetBoardComposer.MachineNameFrom(machineId) ?? machineId;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static string EngineName(string value) => value.ToLowerInvariant() switch
    {
        "claude" => "Claude",
        "codex" => "Codex",
        "grok" => "Grok",
        _ => value
    };

    private static bool IsWord(string value) => value.Length is > 0 and <= 128 && !value.Any(char.IsWhiteSpace);

    private static int? Number(string text) => int.TryParse(text, out var number) && number > 0 ? number : null;

    [GeneratedRegex(@"\Aproject ([0-9]+)\z", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectPart();

    [GeneratedRegex(@"\APR #([0-9]*)\z", RegexOptions.IgnoreCase)]
    private static partial Regex PullPart();

    [GeneratedRegex(@"\A(?:card #([0-9]+)|no linked card)\z", RegexOptions.IgnoreCase)]
    private static partial Regex CardPart();

    [GeneratedRegex(@"\A(?:p(?<project>[0-9]+) )?(?<lane>\S+)(?: PR #(?<pull>[0-9]*))?\z")]
    private static partial Regex SummaryLine();

    [GeneratedRegex(@"\brunning ([0-9]+) min\b")]
    private static partial Regex RunningMinutes();
}
