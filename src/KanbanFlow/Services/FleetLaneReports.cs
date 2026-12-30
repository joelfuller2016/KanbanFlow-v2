using System.Text.RegularExpressions;

namespace KanbanFlow.Services;

/// <summary>What one lane said about itself in its latest work preview.</summary>
/// <param name="ProjectId">The project named by the reporter, when it names one.</param>
/// <param name="HasHeader">False when the header was cut off, so the card, engine and branch are unknown.</param>
/// <param name="PullUrl">The pull request's address, when the lane's own output gives exactly one for its number.</param>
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
    bool HasHeader = true,
    string? PullUrl = null);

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

    public static readonly FleetLaneReportSet Empty = new([], [], new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));

    private readonly IReadOnlyList<FleetLaneReport> elsewhere;
    private readonly HashSet<string> replacedSlots;
    private readonly HashSet<string> occupiedSlots;
    private readonly HashSet<string> foreignSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> workElsewhere = new(StringComparer.OrdinalIgnoreCase);

    private FleetLaneReportSet(
        IReadOnlyList<FleetLaneReport> current, IReadOnlyList<FleetLaneReport> elsewhere,
        HashSet<string> replacedSlots, HashSet<string> occupiedSlots)
    {
        Current = current;
        this.elsewhere = elsewhere;
        this.replacedSlots = replacedSlots;
        this.occupiedSlots = occupiedSlots;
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

        var assignments = input.SlotAssignments.Where(a => !tasks.Contains(a.TaskId))
            .Concat(input.Tasks.Select(t => FleetSlotAssignment.From(t, projectId, input.UtcNow)).OfType<FleetSlotAssignment>()).ToArray();
        var settled = Settle(input.Previews, input.Leases, input.Machines, CardProject, input.MachineProjects, assignments, input.UtcNow);
        var all = settled.Lanes.Select(l => l.Report).ToArray();
        var mine = settled.Lanes.Where(l => l.ProjectId == projectId).Select(l => l.Report).ToArray();
        var leases = settled.Leases.Where(l => l.ProjectId == projectId || tasks.Contains(l.TaskId)).ToArray();
        var set = new FleetLaneReportSet(
            mine, settled.Lanes.Where(l => l.ProjectId != projectId).Select(l => l.Report).ToArray(),
            settled.ReplacedSlots, settled.OccupiedSlots);
        return input with
        {
            LaneReports = set,
            Leases = leases,
            Previews = settled.Previews.Where(p => p.ProjectId == projectId).Select(p => p.Preview).ToArray(),
            Machines = input.Machines.Select(m => m.IsVm ? m : ScopeMachine(m)).ToArray()
        };

        TeamMachine ScopeMachine(TeamMachine machine)
        {
            if (HeartbeatLostItsSlot())
                machine = machine with { CurrentCardId = null, WorktreeBranch = null, EngineStatus = null };
            var beatCard = BeatCard(machine, CardProject);
            var beatProject = beatCard is int card ? CardProject(card) : null;
            var beatLane = BeatLane(machine);
            if (machine.CurrentCardId is null && TextCardIsAWorker()) machine = machine with { CurrentCardId = beatCard };
            var foreignBeat = beatProject is int owner && owner != projectId;
            var foreignPc = input.EnabledProjects.TryGetValue(machine.Name, out var enabled) && !enabled.Contains(projectId)
                || input.MachineProjects.TryGetValue(machine.Name, out var only) && only != projectId;

            // A lane that nothing places works for some project, but not certainly this one, so only its idle name may stay.
            var lanes = new List<FleetLane>();
            var removed = new List<string>();
            foreach (var lane in machine.Lanes)
            {
                var running = FleetBoardComposer.LaneIsRunning(lane.State);
                var owned = set.Replaced(machine.Name, lane.Name) ? false : IsMine(lane.Name);
                if (owned == true) lanes.Add(lane);
                else if (owned is null && !running) lanes.Add(lane with { Reference = null });
                else if (running) removed.Add(lane.Name);
            }

            // Lanes without an inventory entry: the composer would draw these from a preview or the process count.
            var drawn = settled.Previews.Select(p => p.Preview)
                .Where(p => SameMachine(p.MachineId, machine.Name)
                    && FleetBoardComposer.PreviewLaneIsCurrent(machine, p.LaneId, input.UtcNow)).Select(p => p.LaneId)
                .Concat(FleetBoardComposer.ProcessLanes(machine).Select(l => l.Lane))
                .Where(lane => !machine.Lanes.Any(l => StationLogic.Same(l.Name, lane)) && IsMine(lane) != true).ToArray();
            var working = settled.Leases.Except(leases).Where(l => SameMachine(l.MachineId, machine.Name)).Select(l => l.LaneId)
                .Concat(set.elsewhere.Where(r => SameMachine(r.MachineId, machine.Name)).Select(r => r.SlotId))
                .Concat(removed).Concat(drawn).Select(SlotFor)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The foreign heartbeat is one more worker, unless it only repeats a lease on the same card.
            if (foreignBeat && machine.CurrentCardId is not null
                && (HeartbeatBesideLease(machine, settled.Leases, input.UtcNow) is not null
                    || !settled.Leases.Any(l => l.TaskId == beatCard && SameMachine(l.MachineId, machine.Name))))
                working.Add(beatLane is not null && IsMine(beatLane) != true ? SlotFor(beatLane)
                    : string.IsNullOrWhiteSpace(machine.WorktreeBranch) ? "heartbeat" : machine.WorktreeBranch);
            set.foreignSlots.UnionWith(working.Concat(machine.Lanes.Select(l => l.Name).Where(l => IsMine(l) == false))
                .Select(lane => SlotKey(machine.Name, lane)));
            // On a PC that does not serve this project, only work tied to one of its cards is shown.
            set.workElsewhere[machine.Name] = foreignPc
                ? Math.Max(working.Count, (machine.ClaudeRuns ?? 0) + (machine.CodexRuns ?? 0))
                : working.Count;

            var local = all.Where(r => SameMachine(r.MachineId, machine.Name)).ToArray();
            // Without a card, the heartbeat belongs to its lane. If it names none, it may describe any lane left out above.
            var foreignLane = beatProject is null && (beatLane is null ? working.Count > 0 : IsMine(beatLane) != true);
            var keepsHeartbeat = !foreignBeat && !foreignLane && (local.Length == 0
                || NamesAnotherLane(machine, local) && !set.Replaced(machine.Name, machine.WorktreeBranch!));
            if (!keepsHeartbeat) return machine with { Lanes = lanes, CurrentCardId = null, WorktreeBranch = null, EngineStatus = null };
            var foreignText = FleetBoardComposer.ParseCardNumber(machine.EngineStatus) is int named
                && CardProject(named) is int textOwner && textOwner != projectId;
            return machine with { Lanes = lanes, EngineStatus = foreignText ? null : machine.EngineStatus };

            FleetLaneReport? ReportOf(string lane, out bool shared) =>
                LaneReport(all, settled.OccupiedSlots, machine, lane, BeatCard(machine, CardProject), settled.Leases, input.UtcNow, out shared);

            string SlotFor(string lane) => ReportOf(lane, out _)?.SlotId ?? lane;

            FleetTaskLeaseView? HolderOf(string lane) => NewestLease(settled.Leases, l => SameMachine(l.MachineId, machine.Name)
                && StationLogic.Same(SlotFor(l.LaneId), SlotFor(lane)) && Utc(l.ExpiresAt) > input.UtcNow);

            // One slot runs one lane. A lease on it, or a card assigned to it later, outranks a heartbeat about other work,
            // which would be a second worker. An edit can date an assignment too late, so then only a quiet heartbeat loses.
            bool HeartbeatLostItsSlot()
            {
                if (BeatLane(machine) is not string lane) return false;
                if (!StationLogic.Same(lane, machine.WorktreeBranch) && FleetBoardComposer.ProcessLanes(machine).Count() > 1) return false;
                var reported = BeatCard(machine, CardProject);
                if (HolderOf(lane) is not { } holder)
                    return reported is not null && AssignedTo(lane) is { } next && next.TaskId != reported
                        && machine.SampleAt?.UtcDateTime is DateTime sampled && next.AssignedAt > sampled
                        && (next.StartKnown || input.UtcNow - sampled > FleetBoardComposer.QuietAfter);
                return reported is null ? Utc(holder.AcquiredAt) > machine.SampleAt?.UtcDateTime : reported != holder.TaskId;
            }

            // A card named only in the status text counts like a sent one when no lease, assignment or running lane covers the slot.
            bool TextCardIsAWorker() => beatCard is not null && beatLane is not null && StationLogic.Same(beatLane, machine.WorktreeBranch)
                && !machine.Lanes.Any(l => StationLogic.Same(l.Name, beatLane) && FleetBoardComposer.LaneIsRunning(l.State))
                && HolderOf(beatLane) is null
                && AssignedTo(beatLane) is var assigned && (assigned is null || assigned.TaskId == beatCard);

            FleetSlotAssignment? AssignedTo(string lane) =>
                NewestAssignment(assignments, a => SameMachine(a.MachineName, machine.Name) && StationLogic.Same(a.LaneId, lane));

            // The one answer to whose lane this is, or null when nothing says. The surest evidence comes first.
            bool? IsMine(string lane)
            {
                var report = ReportOf(lane, out var shared);
                if (shared) return null;
                if (report is not null) return mine.Contains(report, ReferenceEqualityComparer.Instance);
                var held = settled.Leases.Where(l => SameMachine(l.MachineId, machine.Name) && StationLogic.Same(l.LaneId, lane)).ToArray();
                if (held.Length > 0) return held.Any(leases.Contains);
                if (beatProject is int beat && StationLogic.Same(machine.WorktreeBranch, lane)) return beat == projectId;

                var previewed = settled.Previews.Where(p => p.ProjectId is not null
                    && SameMachine(p.Preview.MachineId, machine.Name) && StationLogic.Same(p.Preview.LaneId, lane)).ToArray();
                var recent = previewed.Where(p => InWindow(p.Preview.CapturedAt, input.UtcNow))
                    .OrderByDescending(p => p.Preview.CapturedAt).ToArray();
                var assigned = AssignedTo(lane);
                if (assigned is not null && (recent.Length == 0 || assigned.AssignedAt >= Utc(recent[0].Preview.CapturedAt)))
                    return assigned.ProjectId == projectId;
                if (recent.Length > 0) return recent[0].ProjectId == projectId;
                if (beatProject is int inferred && StationLogic.Same(beatLane, lane)) return inferred == projectId;
                if (foreignPc) return false;
                if (input.MachineProjects.ContainsKey(machine.Name)) return true;
                return previewed.Length == 0 ? null : previewed.Any(p => p.ProjectId == projectId);
            }
        }
    }

    private static FleetSlotAssignment? NewestAssignment(
        IEnumerable<FleetSlotAssignment> assignments, Func<FleetSlotAssignment, bool> match) =>
        assignments.Where(match).OrderByDescending(a => a.AssignedAt).ThenByDescending(a => a.TaskId).FirstOrDefault();

    /// <summary>
    /// The report behind a lane of the PC inventory or heartbeat. Lanes of two projects can have one name. Then the card
    /// of the heartbeat or lease under that name tells which is meant, and <paramref name="shared"/> is true when neither does.
    /// </summary>
    private static FleetLaneReport? LaneReport(
        IReadOnlyList<FleetLaneReport> reports, HashSet<string> occupied, TeamMachine machine, string lane, int? beatCard,
        IReadOnlyList<FleetTaskLeaseView> leases, DateTime utcNow, out bool shared)
    {
        var found = Matching(reports, occupied, machine.Name, lane);
        shared = false;
        if (found.Length < 2) return found.FirstOrDefault();
        var meant = found.Where(r => r.TaskId is int card
            && (card == beatCard && (StationLogic.Same(machine.WorktreeBranch, lane) || StationLogic.Same(machine.WorktreeBranch, r.SlotId))
                || leases.Any(l => l.TaskId == card && SameMachine(l.MachineId, machine.Name)
                    && StationLogic.Same(l.LaneId, lane) && Utc(l.ExpiresAt) > utcNow))).ToArray();
        shared = meant.Length != 1;
        return shared ? null : meant[0];
    }

    /// <summary>The card of a PC heartbeat. Its status text counts when no card id was sent and the named card exists.</summary>
    private static int? BeatCard(TeamMachine machine, Func<int, int?> cardProject) =>
        machine.CurrentCardId
        ?? (FleetBoardComposer.ParseCardNumber(machine.EngineStatus) is int named && cardProject(named) is not null ? named : null);

    /// <summary>The lane a PC heartbeat describes: the one it names, else the only one running.</summary>
    private static string? BeatLane(TeamMachine machine)
    {
        var name = machine.WorktreeBranch;
        if (!string.IsNullOrWhiteSpace(name)
            && (!name.Contains('/') || machine.Lanes.Any(l => StationLogic.Same(l.Name, name)))) return name;
        var running = machine.Lanes.Where(l => FleetBoardComposer.LaneIsRunning(l.State)).ToArray();
        return running.Length == 1 ? running[0].Name : null;
    }

    /// <summary>Every card a PC heartbeat names, so the caller can look up their projects.</summary>
    public static IEnumerable<int> HeartbeatCards(IEnumerable<TeamMachine> machines) =>
        machines.SelectMany(m => new[] { m.CurrentCardId, FleetBoardComposer.ParseCardNumber(m.EngineStatus) }).OfType<int>();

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
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow,
        IReadOnlyList<TeamMachine>? machines = null, IReadOnlyList<FleetSlotAssignment>? assignments = null) =>
        Settle(previews, leases, machines ?? [], id => cardProjects.TryGetValue(id, out var owner) ? owner : null,
            machineProjects, assignments ?? [], utcNow).Lanes;

    /// <summary>The previews that may be shown on one project's board.</summary>
    public static IReadOnlyList<FleetWorkPreviewView> PreviewsFor(
        int projectId, IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow,
        IReadOnlyList<TeamMachine>? machines = null, IReadOnlyList<FleetSlotAssignment>? assignments = null) =>
        Settle(previews, leases, machines ?? [], id => cardProjects.TryGetValue(id, out var owner) ? owner : null,
            machineProjects, assignments ?? [], utcNow)
            .Previews.Where(p => p.ProjectId == projectId).Select(p => p.Preview).ToArray();

    private sealed record Settled(
        IReadOnlyList<FleetPlacedLane> Lanes,
        IReadOnlyList<(FleetWorkPreviewView Preview, int? ProjectId)> Previews,
        IReadOnlyList<FleetTaskLeaseView> Leases,
        HashSet<string> ReplacedSlots,
        HashSet<string> OccupiedSlots);

    /// <summary>One stored preview, what it reports, and the lane it is: PC, resolved project and lane name.</summary>
    private sealed record Entry(FleetWorkPreviewView Preview, FleetLaneReport? Report, int? ProjectId, string LaneKey);

    private static Settled Settle(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyList<TeamMachine> machines, Func<int, int?> cardProject,
        IReadOnlyDictionary<string, int> machineProjects, IReadOnlyList<FleetSlotAssignment> assignments, DateTime utcNow)
    {
        // A preview dated in the future comes from a wrong clock. It replaces nothing and says nothing about current work.
        previews = previews.Where(p => Utc(p.CapturedAt) - utcNow <= ClockSkew).ToArray();
        int? CardProject(int? card) => card is int id
            ? cardProject(id) ?? leases.FirstOrDefault(l => l.TaskId == id)?.ProjectId : null;
        int? MachineProject(string machineId) =>
            machineProjects.TryGetValue(MachineName(machineId), out var only) ? only : null;

        // A lane name can also be the id of another physical slot. Then the name is no proof of which slot is meant.
        bool NamesOtherSlot(FleetLaneReport report) => previews.Any(p => SameMachine(p.MachineId, report.MachineId)
            && StationLogic.Same(p.LaneId, report.LaneName) && !StationLogic.Same(p.LaneId, report.SlotId)
            && InWindow(p.CapturedAt, utcNow));

        var read = previews.Select(preview =>
        {
            if (Parse(preview) is not { } report) return new Entry(preview, null, null, "");
            var project = CardProject(report.TaskId) ?? report.ProjectId
                ?? LeaseBehind(report, leases, !NamesOtherSlot(report), utcNow)?.ProjectId;
            if (report.HasHeader)
            {
                // This lane says it has no card, so the stored one is left over.
                project ??= CardProject(BeatOn(preview with { TaskId = null }, report).Card) ?? AssignedProject(preview);
            }
            else
            {
                // A cut header leaves the same evidence as a plain preview.
                project ??= PreviewProject(preview, leases, report);
                if (SlotLease(preview, leases) is null && BeatOn(preview, report).Card is int beat && CardProject(beat) == project)
                    report = report with { TaskId = beat };
            }
            return new Entry(preview, report, project, SlotKey(report.MachineId, project + "/" + report.LaneName));
        }).ToArray();
        // A lane can move between slots, and the old slot keeps its last preview. Only the newest one is the lane.
        var newest = read.Where(e => e.Report is not null).GroupBy(e => e.LaneKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.Report!.CapturedAt)!, StringComparer.OrdinalIgnoreCase);
        bool Moved(Entry e) => e.Report is not null && !ReferenceEquals(newest[e.LaneKey], e);
        var occupied = read.Where(e => !Moved(e) && InWindow(e.Preview.CapturedAt, utcNow))
            .Select(e => SlotKey(e.Preview.MachineId, e.Preview.LaneId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool NameIsFree(FleetLaneReport report) => !occupied.Contains(SlotKey(report.MachineId, report.LaneName));
        // Lanes of two projects can have the same name, and then the name alone does not identify a slot.
        bool NameIsUnique(Entry e) => NameIsFree(e.Report!)
            && !read.Any(other => !ReferenceEquals(other, e) && other.Report is not null && !Moved(other)
                && IsLane(other.Report, e.Report!.MachineId, e.Report.LaneName));

        var kept = read.Where(e => !StartedLater(e, Moved(e), e.Report is not null && !Moved(e) && NameIsUnique(e))).ToArray();
        var stated = kept.Where(e => e.Report is not null && !Moved(e) && InWindow(e.Report.CapturedAt, utcNow))
            .Select(e => new FleetPlacedLane(
                WithLease(e.Report!, leases, NameIsFree(e.Report!), utcNow), e.ProjectId)).ToArray();
        var statements = stated.Select(l => l.Report).ToArray();
        var current = stated.Select(l => l with { Report = WithInventory(l.Report) }).ToArray();
        var reports = current.Select(l => l.Report).ToArray();

        // The slot a lane left is only blocked while that lane still reports from its new slot.
        var left = kept.Where(e => Moved(e) && InWindow(newest[e.LaneKey].Report!.CapturedAt, utcNow))
            .Select(e => (Old: e.Report!, New: newest[e.LaneKey].Report!)).ToArray();
        var held = leases.Where(lease =>
        {
            if (left.Any(m => InSlot(m.Old, lease.MachineId, lease.LaneId) && Utc(lease.AcquiredAt) <= m.New.CapturedAt)) return false;
            // What is left here is older than the report, so the lane has since moved on to other work.
            var holders = Matching(reports, occupied, lease.MachineId, lease.LaneId);
            return holders.Length == 0 || !holders.All(r => Contradicts(r, lease));
        }).ToArray();
        // One slot runs one lane. Of two projects' leases on it the newest holds it, or both boards would show its output.
        string LeaseSlot(FleetTaskLeaseView lease) => SlotKey(lease.MachineId,
            Matching(reports, occupied, lease.MachineId, lease.LaneId).FirstOrDefault()?.SlotId ?? lease.LaneId);
        var liveLeases = held.GroupBy(LeaseSlot, StringComparer.OrdinalIgnoreCase).SelectMany(slot =>
        {
            var holder = NewestLease(slot, l => Utc(l.ExpiresAt) > utcNow);
            return holder is null ? slot : slot.Where(l => l.ProjectId == holder.ProjectId);
        }).ToArray();
        var replaced = left.Select(m => SlotKey(m.Old.MachineId, m.Old.SlotId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        replaced.ExceptWith(liveLeases.Select(l => SlotKey(l.MachineId, l.LaneId)));

        return new(
            current,
            kept.Where(e => !Moved(e)).Select(e => (e.Preview, e.Report is null ? PreviewProject(e.Preview, liveLeases) : e.ProjectId)).ToArray(),
            liveLeases,
            replaced,
            occupied);

        FleetTaskLeaseView? SlotLease(FleetWorkPreviewView preview, IReadOnlyList<FleetTaskLeaseView> from) =>
            NewestLease(from, l => SameMachine(l.MachineId, preview.MachineId)
                && StationLogic.Same(l.LaneId, preview.LaneId) && Utc(l.ExpiresAt) > utcNow);

        // The project a preview's text belongs to, or null when the evidence is missing or contradicts itself.
        int? PreviewProject(FleetWorkPreviewView preview, IReadOnlyList<FleetTaskLeaseView> from, FleetLaneReport? report = null)
        {
            var lease = SlotLease(preview, from);
            var (beat, unsure) = lease is null ? BeatOn(preview, report) : (null, false);
            var slotCard = lease?.TaskId ?? beat;
            if (TextCard(preview) is not null) return CardProject(PlainCard(preview, slotCard));
            if (unsure) return null;
            // A stored card can be left from an earlier update, so without support from the text the slot's work comes first.
            return CardProject(slotCard ?? preview.TaskId) ?? AssignedProject(preview);
        }

        // The card a fresh heartbeat gives for this preview's slot. The heartbeat has no start time, so one sent after the
        // capture may already be about the next lane: soon after, a stored card of another project makes it unsure,
        // and later on it says nothing about the preview.
        (int? Card, bool Unsure) BeatOn(FleetWorkPreviewView preview, FleetLaneReport? report)
        {
            var beat = machines.FirstOrDefault(m => !m.IsVm && SameMachine(m.Name, preview.MachineId)
                && (StationLogic.Same(m.WorktreeBranch, preview.LaneId)
                    || report is not null && StationLogic.Same(m.WorktreeBranch, report.LaneName) && OnlyOneIsNamed(preview, report.LaneName))
                && m.SampleAt is DateTimeOffset at && utcNow - at.UtcDateTime <= FleetBoardComposer.QuietAfter);
            if (beat is null || BeatCard(beat, id => CardProject(id)) is not int card) return (null, false);
            var after = beat.SampleAt!.Value.UtcDateTime - Utc(preview.CapturedAt);
            if (after <= TimeSpan.Zero || preview.TaskId == card) return (card, false);
            if (after > FleetBoardComposer.QuietAfter) return (null, false);
            return CardProject(preview.TaskId) is int stored && stored != CardProject(card) ? (null, true) : (card, false);
        }

        bool OnlyOneIsNamed(FleetWorkPreviewView preview, string name) => !previews.Any(p => !ReferenceEquals(p, preview)
            && SameMachine(p.MachineId, preview.MachineId) && InWindow(p.CapturedAt, utcNow)
            && (StationLogic.Same(p.LaneId, name) || StationLogic.Same(Parse(p)?.LaneName, name)));

        // The card assigned to the slot when the preview was taken outranks the project the PC is enabled for.
        int? AssignedProject(FleetWorkPreviewView preview)
        {
            var captured = Utc(preview.CapturedAt);
            bool Here(FleetSlotAssignment a) => SameMachine(a.MachineName, preview.MachineId) && StationLogic.Same(a.LaneId, preview.LaneId);
            return NewestAssignment(assignments, a => Here(a) && a.AssignedAt <= captured)?.ProjectId
                ?? MachineProject(preview.MachineId)
                // Without a claim time the assignment is dated by the card's last edit, so it may be older than it looks.
                ?? NewestAssignment(assignments, a => Here(a) && !a.StartKnown
                    && a.AssignedAt - captured <= FleetBoardComposer.QuietAfter)?.ProjectId;
        }

        // A card named in the text says what the text is about, even when the slot now works on something else.
        // Only a stored card that the slot's current work confirms outranks it.
        int? PlainCard(FleetWorkPreviewView preview, int? slotCard) =>
            TextCard(preview) is not int text || preview.TaskId is int stored && stored == slotCard ? preview.TaskId : text;

        int? TextCard(FleetWorkPreviewView preview) =>
            FleetBoardComposer.CardInText(preview) is int text && CardProject(text) is not null ? text : null;

        // True when the slot was given to different work after this preview was captured.
        bool StartedLater(Entry entry, bool moved, bool matchName)
        {
            var (preview, report) = (entry.Preview, entry.Report);
            var captured = Utc(preview.CapturedAt);
            var late = utcNow - captured > FleetBoardComposer.QuietAfter;
            bool Here(string machineId, string laneId) => SameMachine(machineId, preview.MachineId)
                && (StationLogic.Same(laneId, preview.LaneId) || matchName && StationLogic.Same(laneId, report!.LaneName));

            if (NewestLease(leases, l => Here(l.MachineId, l.LaneId) && Utc(l.ExpiresAt) > utcNow) is { } lease)
            {
                var card = report is null ? PlainCard(preview, lease.TaskId) : report.TaskId;
                // Renewing keeps the acquisition time, so a later one is a new run even on the same card and engine.
                // A plain preview of that card is still a picture of it. The composer reads no pull request from it.
                if (Utc(lease.AcquiredAt) > captured && (report is not null || lease.TaskId != card)) return true;
                var otherWork = report is null ? card is not null && lease.TaskId != card : Contradicts(report, lease);
                if (late && otherWork && FleetBoardComposer.IsActiveLease(lease, utcNow)) return true;
            }

            // A heartbeat has no start time, so it only replaces a report that already went quiet or moved away.
            return report is not null && (late || moved) && machines.Any(m => !m.IsVm
                && BeatCard(m, id => CardProject(id)) is int beat && beat != report.TaskId
                && m.SampleAt is DateTimeOffset at && at.UtcDateTime > captured
                && utcNow - at.UtcDateTime <= FleetBoardComposer.QuietAfter
                && m.WorktreeBranch is string lane && Here(m.Name, lane));
        }

        // Once a report is late, a newer inventory entry for its lane knows the current pull request better.
        FleetLaneReport WithInventory(FleetLaneReport report)
        {
            if (IsFresh(report, utcNow)) return report;
            var machine = machines.FirstOrDefault(m => !m.IsVm && SameMachine(m.Name, report.MachineId));
            if (machine is null || machine.SampleAt is DateTimeOffset at && at.UtcDateTime <= report.CapturedAt) return report;
            var lane = machine.Lanes.FirstOrDefault(l => StationLogic.Same(l.Name, report.SlotId))
                ?? machine.Lanes.FirstOrDefault(l => StationLogic.Same(l.Name, report.LaneName)
                    && ReferenceEquals(report, LaneReport(statements, occupied, machine, l.Name,
                        BeatCard(machine, id => CardProject(id)), leases, utcNow, out _)));
            if (lane?.Reference is not string reference || !FleetBoardComposer.LaneIsRunning(lane.State)
                || !FleetBoardComposer.TryPull(reference, out var number, out var url)) return report;
            var address = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? url : null;
            var sameNumber = number == report.PullNumber;
            // Numbers repeat across repositories, so the same number at another address is other work.
            if (sameNumber && (address is null || StationLogic.Same(address, report.PullUrl))) return report;
            return report with { PullNumber = number, PullUrl = address, Branch = sameNumber && report.PullUrl is null ? report.Branch : null };
        }
    }

    /// <summary>A live claim on the slot fills in a card or engine the report does not give.</summary>
    private static FleetLaneReport WithLease(
        FleetLaneReport report, IReadOnlyList<FleetTaskLeaseView> leases, bool byName, DateTime utcNow)
    {
        if (report is { TaskId: not null, Engine: not null }) return report;
        var lease = LeaseBehind(report, leases, byName, utcNow);
        if (!FleetBoardComposer.IsActiveLease(lease, utcNow)) return report;
        return report with
        {
            TaskId = lease!.TaskId,
            Engine = report.Engine ?? (string.IsNullOrWhiteSpace(lease.Provider) ? null : lease.Provider)
        };
    }

    /// <summary>
    /// The lease this report was made under, if any. Its own slot counts before its lane name, and the name counts
    /// only when it is not the id of a slot that reports for itself.
    /// </summary>
    private static FleetTaskLeaseView? LeaseBehind(
        FleetLaneReport report, IReadOnlyList<FleetTaskLeaseView> leases, bool byName, DateTime utcNow)
    {
        bool Fits(FleetTaskLeaseView lease) => Utc(lease.ExpiresAt) > utcNow
            && Utc(lease.AcquiredAt) <= report.CapturedAt && !Contradicts(report, lease);
        return NewestLease(leases, l => InSlot(report, l.MachineId, l.LaneId) && Fits(l))
            ?? (byName ? NewestLease(leases, l => IsLane(report, l.MachineId, l.LaneId) && Fits(l)) : null);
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

    private static bool InWindow(DateTime capturedAt, DateTime utcNow) =>
        utcNow - Utc(capturedAt) <= KeepFor && utcNow - Utc(capturedAt) >= -ClockSkew;

    public static bool IsFresh(FleetLaneReport report, DateTime utcNow) =>
        utcNow - report.CapturedAt <= FleetBoardComposer.QuietAfter;

    /// <summary>Finds a lane by slot, or by the name it reports, which is what PC inventories list.</summary>
    public FleetLaneReport? Find(string? machineId, string? laneId) =>
        machineId is null || laneId is null ? null : Matching(Current, occupiedSlots, machineId, laneId).FirstOrDefault();

    public IEnumerable<FleetLaneReport> For(TeamMachine machine) =>
        Current.Where(r => SameMachine(r.MachineId, machine.Name));

    /// <summary>True when lanes of any project report from this PC, so process counts are not turned into lanes.</summary>
    public bool Reports(TeamMachine machine) =>
        Current.Concat(elsewhere).Any(r => SameMachine(r.MachineId, machine.Name));

    /// <summary>Known runs on this PC that belong to other projects. Process counts include them.</summary>
    public int WorkElsewhere(TeamMachine machine) => workElsewhere.GetValueOrDefault(machine.Name);

    /// <summary>True when this lane is known to work for another project, so nothing may draw it here.</summary>
    public bool BelongsElsewhere(TeamMachine machine, string laneId) => foreignSlots.Contains(SlotKey(machine.Name, laneId));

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

    /// <summary>
    /// The lane named by a PC heartbeat that is on the same card as a lease from a different slot. The lease does not
    /// say its branch, so only a name that is certainly a slot counts, and only a sample taken during both runs.
    /// </summary>
    public static string? HeartbeatBesideLease(TeamMachine machine, IReadOnlyList<FleetTaskLeaseView> leases, DateTime utcNow)
    {
        var name = machine.WorktreeBranch;
        if (string.IsNullOrWhiteSpace(name) || machine.CurrentCardId is not int card || machine.SampleAt is not DateTimeOffset at
            || utcNow - at.UtcDateTime > FleetBoardComposer.QuietAfter
            || !SlotName().IsMatch(name) && !machine.Lanes.Any(l => StationLogic.Same(l.Name, name))) return null;
        var local = leases.Where(l => SameMachine(l.MachineId, machine.Name)).ToArray();
        return !local.Any(l => StationLogic.Same(l.LaneId, name))
            && local.Any(l => l.TaskId == card && FleetBoardComposer.IsActiveLease(l, utcNow) && Utc(l.AcquiredAt) <= at.UtcDateTime)
            ? name : null;
    }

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
        var report = header is null || summary is not null && !StationLogic.Same(summary.LaneName, header.LaneName)
            ? summary
            : header with { ProjectId = header.ProjectId ?? summary?.ProjectId };
        return report is null ? null : report with { PullUrl = OwnPullUrl(preview, report.PullNumber) };
    }

    /// <summary>The address of this pull request in the lane's own output. Numbers repeat, so two addresses give none.</summary>
    private static string? OwnPullUrl(FleetWorkPreviewView preview, int? pull)
    {
        if (pull is not int number) return null;
        var urls = new[] { preview.SummaryText, preview.TerminalTail, preview.DiffSummary }
            .SelectMany(text => PullAddress().Matches(text ?? "").Select(m => m.Value))
            .Where(url => MirroredDescription.ItemNumberForUrl(url, "pull") == number.ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return urls.Length == 1 ? urls[0] : null;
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
            || pull.Success && Number(pull.Groups[1].Value) is null) return null;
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

    /// <summary>The reports from a slot, or when nothing reports from a slot of that id, those that use it as their name.</summary>
    private static FleetLaneReport[] Matching(
        IReadOnlyList<FleetLaneReport> reports, HashSet<string> occupied, string machineId, string laneId)
    {
        var slot = reports.Where(r => InSlot(r, machineId, laneId)).ToArray();
        return slot.Length > 0 || occupied.Contains(SlotKey(machineId, laneId)) ? slot
            : reports.Where(r => IsLane(r, machineId, laneId)).ToArray();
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

    [GeneratedRegex(@"https://github\.com/[\w.-]+/[\w.-]+/pull/[0-9]+\b", RegexOptions.IgnoreCase)]
    private static partial Regex PullAddress();

    [GeneratedRegex(@"\brunning ([0-9]+) min\b")]
    private static partial Regex RunningMinutes();
}
