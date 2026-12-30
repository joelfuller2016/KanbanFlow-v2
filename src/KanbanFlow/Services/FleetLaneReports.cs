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
            : input.CardProjects.TryGetValue(id, out var owner) ? owner
            : input.Leases.FirstOrDefault(l => l.TaskId == id)?.ProjectId;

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
            Machines = input.Machines.Select(m => m.IsVm ? m : ScopeMachine(m)).ToArray()
        };

        TeamMachine ScopeMachine(TeamMachine machine)
        {
            var beatProject = machine.CurrentCardId is int card ? CardProject(card) : null;
            var foreignCard = beatProject is int owner && owner != projectId;
            var foreignPc = input.EnabledProjects.TryGetValue(machine.Name, out var enabled) && !enabled.Contains(projectId)
                || input.MachineProjects.TryGetValue(machine.Name, out var only) && only != projectId;
            var lanes = machine.Lanes.Where(lane => !set.Replaced(machine.Name, lane.Name) && IsMine(lane.Name)).ToArray();

            var elsewhere = settled.Leases.Except(leases).Where(l => SameMachine(l.MachineId, machine.Name)).Select(l => l.LaneId)
                .Concat(machine.Lanes.Except(lanes).Where(l => FleetBoardComposer.LaneIsRunning(l.State)).Select(l => l.Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (foreignCard && !settled.Leases.Any(l => l.TaskId == machine.CurrentCardId && SameMachine(l.MachineId, machine.Name)))
                elsewhere.Add(string.IsNullOrWhiteSpace(machine.WorktreeBranch) ? "heartbeat" : machine.WorktreeBranch);
            // On a PC that does not serve this project, only work tied to one of its cards is shown.
            set.workElsewhere[machine.Name] = foreignPc
                ? Math.Max(elsewhere.Count, (machine.ClaudeRuns ?? 0) + (machine.CodexRuns ?? 0))
                : elsewhere.Count;

            var local = all.Where(r => SameMachine(r.MachineId, machine.Name)).ToArray();
            var keepsHeartbeat = !foreignCard && (local.Length == 0
                || NamesAnotherLane(machine, local) && !set.Replaced(machine.Name, machine.WorktreeBranch!));
            return keepsHeartbeat
                ? machine with { Lanes = lanes }
                : machine with { Lanes = lanes, CurrentCardId = null, WorktreeBranch = null, EngineStatus = null };

            // The inventory lists the lanes of every project, so each one needs an owner. The surest evidence comes first.
            bool IsMine(string lane)
            {
                var reports = Matching(all, machine.Name, lane);
                if (reports.Length > 0) return reports.Any(r => mine.Contains(r, ReferenceEqualityComparer.Instance));
                var held = settled.Leases.Where(l => SameMachine(l.MachineId, machine.Name) && StationLogic.Same(l.LaneId, lane)).ToArray();
                if (held.Length > 0) return held.Any(leases.Contains);
                if (beatProject is int beat && StationLogic.Same(machine.WorktreeBranch, lane)) return beat == projectId;
                var previewed = settled.Previews.Where(p => p.ProjectId is not null
                    && SameMachine(p.Preview.MachineId, machine.Name) && StationLogic.Same(p.Preview.LaneId, lane)).ToArray();
                var recent = previewed.Where(p => input.UtcNow - Utc(p.Preview.CapturedAt) <= KeepFor).ToArray();
                // A card id sent with the preview outranks the PC's assignment. A card only mentioned in its text does not.
                var sent = recent.Where(p => p.Preview.TaskId is not null).ToArray();
                if (sent.Length > 0) return sent.Any(p => p.ProjectId == projectId);
                if (foreignPc) return false;
                if (input.MachineProjects.ContainsKey(machine.Name)) return true;
                var last = recent.Length > 0 ? recent : previewed;
                return last.Length == 0 || last.Any(p => p.ProjectId == projectId);
            }
        }
    }

    /// <summary>
    /// A PC keeps one heartbeat, so lanes overwrite each other's. Beside lane reports it is used only when it
    /// names a lane that none of those reports describe. The card may be the same, since lanes can share one.
    /// </summary>
    private static bool NamesAnotherLane(TeamMachine machine, FleetLaneReport[] reports)
    {
        var name = machine.WorktreeBranch;
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (reports.Any(r => IsLane(r, machine.Name, name) || StationLogic.Same(r.Branch, name))) return false;
        // A report that lost its header cannot rule out that the name is its branch, unless the name is a slot.
        return machine.Lanes.Any(l => StationLogic.Same(l.Name, name))
            || !name.Contains('/') && (reports.All(r => r.HasHeader) || SlotName().IsMatch(name));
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
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow,
        IReadOnlyList<TeamMachine>? machines = null) =>
        Settle(previews, leases, machines ?? [], id => cardProjects.TryGetValue(id, out var owner) ? owner : null, machineProjects, utcNow)
            .Previews.Where(p => p.ProjectId == projectId).Select(p => p.Preview).ToArray();

    private sealed record Settled(
        IReadOnlyList<FleetPlacedLane> Lanes,
        IReadOnlyList<(FleetWorkPreviewView Preview, int? ProjectId)> Previews,
        IReadOnlyList<FleetTaskLeaseView> Leases,
        HashSet<string> ReplacedSlots);

    /// <summary>One stored preview, what it reports, and the lane it is: PC, resolved project and lane name.</summary>
    private sealed record Entry(FleetWorkPreviewView Preview, FleetLaneReport? Report, int? ProjectId, string LaneKey);

    private static Settled Settle(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyList<TeamMachine> machines, Func<int, int?> cardProject,
        IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow)
    {
        int? CardProject(int? card) => card is int id
            ? cardProject(id) ?? leases.FirstOrDefault(l => l.TaskId == id)?.ProjectId : null;
        int? MachineProject(string machineId) =>
            machineProjects.TryGetValue(MachineName(machineId), out var only) ? only : null;

        var read = previews.Select(preview =>
        {
            if (Parse(preview) is not { } report) return new Entry(preview, null, null, "");
            var project = CardProject(report.TaskId) ?? report.ProjectId
                ?? LeaseBehind(report, leases, utcNow)?.ProjectId ?? MachineProject(report.MachineId);
            return new Entry(preview, report, project, SlotKey(report.MachineId, project + "/" + report.LaneName));
        }).ToArray();
        // A lane can move between slots, and the old slot keeps its last preview. Only the newest one is the lane.
        var newest = read.Where(e => e.Report is not null).GroupBy(e => e.LaneKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.Report!.CapturedAt)!, StringComparer.OrdinalIgnoreCase);
        bool Moved(Entry e) => e.Report is not null && !ReferenceEquals(newest[e.LaneKey], e);
        bool InWindow(FleetLaneReport report) =>
            utcNow - report.CapturedAt <= KeepFor && utcNow - report.CapturedAt >= -ClockSkew;
        // Lanes of two projects can have the same name, and then the name alone does not identify a slot.
        bool NameIsUnique(Entry e) => !read.Any(other => !ReferenceEquals(other, e) && other.Report is not null && !Moved(other)
            && IsLane(other.Report, e.Report!.MachineId, e.Report.LaneName));

        var kept = read.Where(e => !StartedLater(
            e.Preview, e.Report, Moved(e), e.Report is not null && !Moved(e) && NameIsUnique(e), leases, machines, utcNow)).ToArray();
        var current = kept.Where(e => e.Report is not null && !Moved(e) && InWindow(e.Report))
            .Select(e => new FleetPlacedLane(WithLease(e.Report!, leases, utcNow), e.ProjectId)).ToArray();
        var reports = current.Select(l => l.Report).ToArray();

        // The slot a lane left is only blocked while that lane still reports from its new slot.
        var left = kept.Where(e => Moved(e) && InWindow(newest[e.LaneKey].Report!))
            .Select(e => (Old: e.Report!, New: newest[e.LaneKey].Report!)).ToArray();
        var liveLeases = leases.Where(lease =>
        {
            if (left.Any(m => InSlot(m.Old, lease.MachineId, lease.LaneId) && Utc(lease.AcquiredAt) <= m.New.CapturedAt)) return false;
            // What is left here is older than the report, so the lane has since moved on to other work.
            var holders = Matching(reports, lease.MachineId, lease.LaneId);
            return holders.Length == 0 || !holders.All(r => Contradicts(r, lease));
        }).ToArray();
        var replaced = left.Select(m => SlotKey(m.Old.MachineId, m.Old.SlotId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        replaced.ExceptWith(liveLeases.Select(l => SlotKey(l.MachineId, l.LaneId)));

        return new(
            current,
            kept.Where(e => !Moved(e)).Select(e => (e.Preview, e.Report is null ? PlainProject(e.Preview) : e.ProjectId)).ToArray(),
            liveLeases,
            replaced);

        // The store keeps a slot's previous card when an update names none, so a stored card that disagrees with
        // the slot's current work counts only when the preview's own text names it too.
        int? PlainProject(FleetWorkPreviewView preview)
        {
            var text = FleetBoardComposer.CardInText(preview);
            var lease = NewestLease(liveLeases, l => SameMachine(l.MachineId, preview.MachineId)
                && StationLogic.Same(l.LaneId, preview.LaneId) && Utc(l.ExpiresAt) > utcNow);
            var slotCard = lease?.TaskId ?? machines.FirstOrDefault(m => !m.IsVm && SameMachine(m.Name, preview.MachineId)
                && StationLogic.Same(m.WorktreeBranch, preview.LaneId) && m.SampleAt is DateTimeOffset at
                && utcNow - at.UtcDateTime <= FleetBoardComposer.QuietAfter)?.CurrentCardId;
            var card = preview.TaskId is int stored && stored == text ? stored : slotCard ?? preview.TaskId ?? text;
            return CardProject(card) ?? lease?.ProjectId ?? MachineProject(preview.MachineId);
        }
    }

    /// <summary>The card a preview is about. Without a lane report, a card named in its text counts too.</summary>
    internal static int? CardOf(FleetWorkPreviewView preview, FleetLaneReport? report) =>
        report is null ? preview.TaskId ?? FleetBoardComposer.CardInText(preview) : report.TaskId;

    /// <summary>True when the slot was given to different work after this preview was captured.</summary>
    private static bool StartedLater(
        FleetWorkPreviewView preview, FleetLaneReport? report, bool moved, bool matchName,
        IReadOnlyList<FleetTaskLeaseView> leases, IReadOnlyList<TeamMachine> machines, DateTime utcNow)
    {
        var captured = Utc(preview.CapturedAt);
        var card = CardOf(preview, report);
        var late = utcNow - captured > FleetBoardComposer.QuietAfter;
        bool Here(string machineId, string laneId) => SameMachine(machineId, preview.MachineId)
            && (StationLogic.Same(laneId, preview.LaneId) || matchName && StationLogic.Same(laneId, report!.LaneName));

        if (NewestLease(leases, l => Here(l.MachineId, l.LaneId) && Utc(l.ExpiresAt) > utcNow) is { } lease)
        {
            // Renewing keeps the acquisition time, so a later one is a new run even on the same card and engine.
            // A plain preview of that card is still a picture of it. The composer reads no pull request from it.
            if (Utc(lease.AcquiredAt) > captured && (report is not null || lease.TaskId != card)) return true;
            var otherWork = report is null ? card is not null && lease.TaskId != card : Contradicts(report, lease);
            if (late && otherWork && FleetBoardComposer.IsActiveLease(lease, utcNow)) return true;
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
        var lease = LeaseBehind(report, leases, utcNow);
        if (!FleetBoardComposer.IsActiveLease(lease, utcNow)) return report;
        return report with
        {
            TaskId = lease!.TaskId,
            Engine = report.Engine ?? (string.IsNullOrWhiteSpace(lease.Provider) ? null : lease.Provider)
        };
    }

    /// <summary>The lease this report was made under, if any. Its own slot counts before its lane name.</summary>
    private static FleetTaskLeaseView? LeaseBehind(
        FleetLaneReport report, IReadOnlyList<FleetTaskLeaseView> leases, DateTime utcNow)
    {
        bool Fits(FleetTaskLeaseView lease) => Utc(lease.ExpiresAt) > utcNow
            && Utc(lease.AcquiredAt) <= report.CapturedAt && !Contradicts(report, lease);
        return NewestLease(leases, l => InSlot(report, l.MachineId, l.LaneId) && Fits(l))
            ?? NewestLease(leases, l => IsLane(report, l.MachineId, l.LaneId) && Fits(l));
    }

    /// <summary>
    /// True when a report and a lease cannot be the same work. A report without a card is compared by the project and
    /// engine it states. GSD is a lease provider but not an engine, so it contradicts none.
    /// </summary>
    private static bool Contradicts(FleetLaneReport report, FleetTaskLeaseView lease)
    {
        if (report.TaskId is int card) return card != lease.TaskId;
        return report.ProjectId is int project && project != lease.ProjectId
            || report.Engine is string engine && !string.IsNullOrWhiteSpace(lease.Provider)
                && !StationLogic.Same(lease.Provider, "GSD") && !StationLogic.Same(engine, lease.Provider);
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

    /// <summary>The enabled projects of each PC that has any, so a PC's lanes stay off boards it does not serve.</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<int>> ProjectsByMachine(
        IEnumerable<(string MachineId, int ProjectId)> enabledAssignments) =>
        enabledAssignments.GroupBy(a => MachineName(a.MachineId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<int>)g.Select(a => a.ProjectId).ToHashSet(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The lane named by a PC heartbeat that no report describes, even when a reporting lane has the same card.</summary>
    public string? HeartbeatLane(TeamMachine machine) =>
        machine.CurrentCardId is not null && !string.IsNullOrWhiteSpace(machine.WorktreeBranch) && Reports(machine)
            ? machine.WorktreeBranch : null;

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
        // A number that cannot be a real id means this line is ordinary output.
        if (project.Success && Number(project.Groups[1].Value) is null
            || pull.Groups[1].Length > 0 && Number(pull.Groups[1].Value) is null) return null;
        if (pull.Success) rest = rest[1..];

        var card = rest.Select(p => CardPart().Match(p)).FirstOrDefault(m => m.Success);
        if (card is null || card.Groups[1].Success && Number(card.Groups[1].Value) is null) return null;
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

    /// <summary>The reports from a slot, or when there are none, those that use the name.</summary>
    private static FleetLaneReport[] Matching(IReadOnlyList<FleetLaneReport> reports, string machineId, string laneId)
    {
        var slot = reports.Where(r => InSlot(r, machineId, laneId)).ToArray();
        return slot.Length > 0 ? slot : reports.Where(r => IsLane(r, machineId, laneId)).ToArray();
    }

    private static bool InSlot(FleetLaneReport report, string machineId, string slotId) =>
        StationLogic.Same(report.SlotId, slotId) && SameMachine(report.MachineId, machineId);

    private static bool IsLane(FleetLaneReport report, string machineId, string laneId) =>
        InSlot(report, machineId, laneId)
        || StationLogic.Same(report.LaneName, laneId) && SameMachine(report.MachineId, machineId);

    private static bool SameMachine(string a, string b) => StationLogic.Same(MachineName(a), MachineName(b));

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

    [GeneratedRegex(@"(?:\A|-)(?:claude|codex|grok|agy)-[0-9]+\z", RegexOptions.IgnoreCase)]
    private static partial Regex SlotName();

    [GeneratedRegex(@"\brunning ([0-9]+) min\b")]
    private static partial Regex RunningMinutes();
}
