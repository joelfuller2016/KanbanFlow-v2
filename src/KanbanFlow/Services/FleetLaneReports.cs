using System.Text.RegularExpressions;
using KanbanFlow.Models;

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
    string? PullUrl = null)
{
    /// <summary>True when the sender cleared the card, which says as much as a header with "no linked card".</summary>
    public bool CardCleared { get; init; }

    /// <summary>True when the lane is known from an earlier report or its card, and this output names neither lane nor engine.</summary>
    public bool IsPlain { get; init; }

    /// <summary>Every address that the lane's own output gives for its pull request number. Several leave <see cref="PullUrl"/> empty.</summary>
    public IReadOnlyList<string> PullUrls { get; init; } = [];

    /// <summary>When the slot first reported under this name, when the store knows.</summary>
    public DateTime? NamedSince { get; init; }

    /// <summary>When the output reached the hub. It tells the order of what has the same time.</summary>
    internal FleetSlotArrival? Arrival { get; init; }

    /// <summary>False when the header was cut off and nothing else tells whether the lane has a card.</summary>
    public bool CardKnown => HasHeader || CardCleared || TaskId is not null;
}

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
    /// <summary>A capture time further ahead than this comes from a wrong clock.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    public static readonly FleetLaneReportSet Empty = new([], [], new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));

    private readonly IReadOnlyList<FleetLaneReport> elsewhere;
    private readonly HashSet<string> replacedSlots;
    private readonly HashSet<string> occupiedSlots;
    private readonly HashSet<string> foreignSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Slot, string? Engine)[]> workElsewhere = new(StringComparer.OrdinalIgnoreCase);
    // The slot behind a lane name that the current reports alone do not give, by PC and name.
    private readonly Dictionary<string, string> namedSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FleetSlotAssignment> claims = [];
    private readonly Dictionary<string, FleetSlotAssignment[]> beatLanes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Engine, string Lane)[]> assignedProcesses = new(StringComparer.OrdinalIgnoreCase);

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

        input = input with { Machines = Named(input.Machines, input.Previews, CardProject, input.UtcNow) };
        var assignments = input.SlotAssignments.Where(a => !tasks.Contains(a.TaskId))
            .Concat(input.Tasks.Select(t => FleetSlotAssignment.From(t, projectId, input.UtcNow)).OfType<FleetSlotAssignment>()
                // The card's text may leave out the machine kind, which the loaded assignment knows.
                .Select(own => input.SlotAssignments.FirstOrDefault(a => a.TaskId == own.TaskId && StationLogic.Same(a.LaneId, own.LaneId)
                    && StationLogic.Same(FleetSlotId.Name(a.MachineName), FleetSlotId.Name(own.MachineName))) is { } known
                    ? own with { MachineName = known.MachineName } : own)).ToArray();
        var settled = Settle(input.Previews, input.Leases, input.Machines, CardProject, input.MachineProjects, assignments, input.UtcNow, input.KnownMachines);
        var all = settled.Lanes.Select(l => l.Report).ToArray();
        var mine = settled.Lanes.Where(l => l.ProjectId == projectId).Select(l => l.Report).ToArray();
        var leases = settled.Leases.Where(l => l.ProjectId == projectId || tasks.Contains(l.TaskId)).ToArray();
        var set = new FleetLaneReportSet(
            mine, settled.Lanes.Where(l => l.ProjectId != projectId).Select(l => l.Report).ToArray(),
            settled.ReplacedSlots, settled.OccupiedSlots);
        foreach (var lease in leases)
        {
            var slot = settled.Names.SlotOf(lease);
            if (UsesOtherName(lease.MachineId, lease.LaneId, slot)) set.namedSlots[SlotKey(lease.MachineId, lease.LaneId)] = slot;
        }
        foreach (var claim in settled.Assignments.Where(a => a.ProjectId == projectId))
            set.claims.Add(UsesOtherName(claim.MachineName, claim.StatedLane ?? claim.LaneId, claim.LaneId) ? claim : claim with { LaneId = claim.StatedLane ?? claim.LaneId });
        return input with
        {
            LaneReports = set,
            Leases = leases,
            Reservations = settled.Reservations.Where(l => l.ProjectId == projectId || tasks.Contains(l.TaskId)).ToArray(),
            Previews = settled.Previews.Where(p => p.ProjectId == projectId).Select(p => p.Preview).ToArray(),
            Machines = input.Machines.Select(m => m.IsVm ? m : ScopeMachine(m)).ToArray()
        };

        // An inventory that lists the lane by its name draws it under that name.
        bool UsesOtherName(string machineId, string name, string slot) => !StationLogic.Same(name, slot)
            && set.Find(machineId, name) is null
            && !input.Machines.Any(m => SameMachine(m.Key, machineId) && m.Lanes.Any(l => StationLogic.Same(l.Name, name)));

        TeamMachine ScopeMachine(TeamMachine observed)
        {
            var pc = new PcSlots(observed, settled, CardProject, input.MachineProjects, input.UtcNow);
            var machine = pc.Machine;
            var onlyThisProject = input.MachineProjects.TryGetValue(machine.Name, out var only) && only == projectId;
            var foreignBeat = pc.BeatProject is int owner && owner != projectId;
            var foreignPc = input.EnabledProjects.TryGetValue(machine.Name, out var enabled) && !enabled.Contains(projectId)
                || input.MachineProjects.ContainsKey(machine.Name) && !onlyThisProject;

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

            var beatLanes = pc.BeatLanes().ToArray();
            set.beatLanes[machine.Name] = [.. beatLanes.Where(a => IsMine(a.LaneId) == true)];
            set.assignedProcesses[machine.Name] = [.. pc.AssignedProcesses().Where(l => IsMine(l.Lane) == true)];

            // Lanes without an inventory entry: the composer would draw these from a preview or the process count.
            var candidates = settled.Previews.Select(p => p.Preview)
                .Where(p => SameMachine(p.MachineId, machine.Name)
                    && FleetBoardComposer.PreviewLaneIsCurrent(machine, p, input.UtcNow)).Select(p => p.LaneId)
                .Concat(FleetBoardComposer.ProcessLanes(machine).Select(l => l.Lane)).Concat(beatLanes.Select(a => a.LaneId))
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(lane => !machine.Lanes.Any(l => StationLogic.Same(l.Name, lane))).ToArray();
            var drawn = candidates.Where(lane => IsMine(lane) != true).ToArray();
            var hasOwnLane = drawn.Length < candidates.Length || lanes.Any(l => FleetBoardComposer.LaneIsRunning(l.State))
                || mine.Any(r => SameMachine(r.MachineId, machine.Key)) || leases.Any(l => SameMachine(l.MachineId, machine.Name));
            // A card named only in the text of a heartbeat for no particular lane is shown on one of this project's lanes.
            if (pc.CardIsFromText && pc.BeatLane is null && hasOwnLane) machine = machine with { CurrentCardId = null };

            var working = settled.Leases.Except(leases).Where(l => SameMachine(l.MachineId, machine.Name)).Select(l => l.LaneId)
                // A late report's process may have ended. While it runs, the inventory or a lease counts it here.
                .Concat(set.elsewhere.Where(r => SameMachine(r.MachineId, machine.Key) && IsFresh(r, input.UtcNow)).Select(r => r.SlotId))
                .Concat(removed).Concat(drawn).Select(pc.SlotFor)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // The foreign heartbeat is one more worker, unless it only repeats a lease on the same card.
            if (foreignBeat && machine.CurrentCardId is not null
                && (HeartbeatBesideLease(machine, settled.Leases, input.UtcNow) is not null
                    || !settled.Leases.Any(l => l.TaskId == machine.CurrentCardId && SameMachine(l.MachineId, machine.Name))))
                working.Add(pc.BeatLane is not null && IsMine(pc.BeatLane) != true ? pc.SlotFor(pc.BeatLane)
                    : string.IsNullOrWhiteSpace(machine.WorktreeBranch) ? "heartbeat" : machine.WorktreeBranch);
            set.foreignSlots.UnionWith(working.Concat(machine.Lanes.Select(l => l.Name).Where(l => IsMine(l) == false))
                .Select(lane => SlotKey(machine.Name, lane)));
            // On a PC that does not serve this project, only work tied to one of its cards is shown.
            var others = working.Select(slot => (slot, set.elsewhere.FirstOrDefault(r => SameMachine(r.MachineId, machine.Key) && StationLogic.Same(r.SlotId, slot))?.Engine
                ?? settled.Leases.FirstOrDefault(l => SameMachine(l.MachineId, machine.Name) && StationLogic.Same(pc.SlotFor(l.LaneId), slot))?.Provider));
            set.workElsewhere[machine.Name] = foreignPc
                ? [.. others, .. Enumerable.Repeat(("", (string?)null), FleetBoardComposer.ResidualProcesses(machine, others))]
                : [.. others];

            var local = all.Where(r => SameMachine(r.MachineId, machine.Key)).ToArray();
            // A heartbeat without a known card belongs to its lane. If it names none, it may describe any lane left out
            // above, so something else must show that it is this project's. A card id that does not exist shows nothing.
            var foreignLane = pc.BeatProject is null && (pc.BeatLane is null
                ? working.Count > 0 || !onlyThisProject && (machine.CurrentCardId is not null || !hasOwnLane)
                : IsMine(pc.BeatLane) != true);
            machine = machine with { HeartbeatSlot = pc.BeatLane };
            var keepsHeartbeat = !foreignBeat && !foreignLane && (local.Length == 0
                || NamesAnotherLane(machine, local, input.UtcNow) && !set.Replaced(machine.Name, pc.BeatLane ?? machine.WorktreeBranch ?? ""));
            if (!keepsHeartbeat) return WithoutHeartbeat(machine) with { Lanes = lanes };
            var foreignText = FleetBoardComposer.LastCard(machine.EngineStatus, id => CardProject(id) is not null) is int named
                && CardProject(named) is int textOwner && textOwner != projectId;
            return machine with { Lanes = lanes, EngineStatus = foreignText ? null : machine.EngineStatus };

            // True or false when something says whose lane this is, null when nothing does.
            bool? IsMine(string lane) => pc.Owner(lane, out var shared) is int project ? project == projectId
                : pc.SlotReports(lane) || foreignPc && !shared ? false : null;
        }
    }

    /// <summary>
    /// What one PC's heartbeat, inventory, leases, previews and card assignments together say about each of its slots.
    /// Boards and the fleet-wide view both ask this, so a lane has the same owner everywhere.
    /// </summary>
    private sealed class PcSlots
    {
        private readonly Settled settled;
        private readonly Func<int, int?> cardProject;
        private readonly IReadOnlyDictionary<string, int> machineProjects;
        private readonly IReadOnlyList<FleetSlotAssignment> assignments;
        private readonly DateTime utcNow;
        private readonly int? observedCard;
        private readonly string? observedSlot;

        public PcSlots(
            TeamMachine machine, Settled settled, Func<int, int?> cardProject, IReadOnlyDictionary<string, int> machineProjects,
            DateTime utcNow)
        {
            (this.settled, this.cardProject, this.machineProjects) = (settled, cardProject, machineProjects);
            (assignments, this.utcNow) = (settled.Assignments, utcNow);
            observedCard = BeatCard(machine, cardProject);
            // From here on a card named in the status text is treated like one sent as an id.
            CardIsFromText = observedCard is not null && observedCard != machine.CurrentCardId;
            Machine = observedCard is null ? machine : machine with { CurrentCardId = observedCard };
            // The report that tied this name to its slot was replaced, so from here on only the slot id is recognized.
            if (Machine.WorktreeBranch is string name && !Machine.Lanes.Any(l => StationLogic.Same(l.Name, name))
                && ReportOf(name, out var several) is null && !several)
                Machine = Machine with { WorktreeBranch = SlotFor(name) };
            observedSlot = FleetLaneReportSet.BeatLane(Machine) is string beatLane ? SlotFor(beatLane) : null;
            // Every view reads the inventory from here, so none of them gives a lane the pull request of its earlier work.
            Machine = Machine with { Lanes = [.. Machine.Lanes.Select(l => FleetBoardComposer.LaneIsRunning(l.State) && HasStopped(l.Name) ? new(l.Name, "idle")
                : l.Reference is not null && ReferenceIsOld(l.Name) ? l with { Reference = null } : l)] };

            if (LostToOtherWork()) Machine = WithoutHeartbeat(Machine);
            // The slot still runs, so its name stays.
            else if (LostToNewerPreview()) Machine = Machine with { CurrentCardId = null, GitBranch = null, EngineStatus = null };
            BeatProject = Machine.CurrentCardId is int card ? cardProject(card) : null;
            BeatLane = FleetLaneReportSet.BeatLane(Machine);
        }

        /// <summary>The PC with its heartbeat's card filled in from the text, or without a heartbeat that newer work replaced.</summary>
        public TeamMachine Machine { get; }
        public bool CardIsFromText { get; }
        public int? BeatProject { get; }
        public string? BeatLane { get; }

        /// <summary>The project a lane works for, or null when nothing says. The surest evidence comes first.</summary>
        /// <param name="shared">True when lanes of several projects use this name and nothing tells which is meant.</param>
        public int? Owner(string lane, out bool shared)
        {
            var report = ReportOf(lane, out shared);
            if (shared) return null;
            if (report is not null) return settled.Lanes.First(l => InSlot(l.Report, report.MachineId, report.SlotId)).ProjectId;
            var held = settled.Leases.FirstOrDefault(l => SameMachine(l.MachineId, Machine.Name)
                && (StationLogic.Same(l.LaneId, lane) || StationLogic.Same(settled.Names.SlotOf(l), SlotFor(lane))));
            if (held is not null) return cardProject(held.TaskId) ?? held.ProjectId;
            if (BeatProject is not null && StationLogic.Same(Machine.WorktreeBranch, lane)) return BeatProject;

            // A preview from before the reporting window describes earlier work, whoever owns the slot now.
            var recent = settled.Previews.Where(p => p.ProjectId is not null && InWindow(p.Preview.CapturedAt, utcNow)
                    && SameMachine(p.Preview.MachineId, Machine.Name) && StationLogic.Same(p.Preview.LaneId, lane))
                .OrderByDescending(p => p.Preview.CapturedAt).FirstOrDefault();
            var assigned = AssignedTo(lane);
            if (assigned is not null && recent.Preview is not null && assigned.AssignedAt < Utc(recent.Preview.CapturedAt)) assigned = null;
            // A heartbeat that names no lane is about the only one running, unless something newer is known of that lane.
            if (BeatProject is not null && StationLogic.Same(BeatLane, lane)
                && !(recent.Preview is not null && Utc(recent.Preview.CapturedAt) > Machine.SampleAt?.UtcDateTime)) return BeatProject;
            if (assigned is not null) return assigned.ProjectId;
            if (recent.Preview is not null) return recent.ProjectId;
            return machineProjects.TryGetValue(Machine.Name, out var only) ? only : null;
        }

        public bool SlotReports(string lane) => ReportOf(lane, out _) is not null;

        public string SlotFor(string lane) => ReportOf(lane, out var shared)?.SlotId
            ?? (shared ? lane : settled.Names.SlotOf(Machine.Name, lane, null));

        /// <summary>True when the lane said after the inventory was taken that it stopped, and nothing newer shows it running.</summary>
        private bool HasStopped(string lane)
        {
            var slot = SlotFor(lane);
            bool Here(string machineId, string laneId) => SameMachine(machineId, Machine.Key) && (StationLogic.Same(laneId, slot) || StationLogic.Same(laneId, lane));
            return settled.EveryBeat.LastOrDefault(b => Here(b.MachineId, settled.Names.SlotOf(b.MachineId, b.Lane, b.Card, b.At))) is { Card: null } stop
                && stop.At > Machine.InventoryAt?.UtcDateTime && HolderOf(lane) is null
                && !settled.Previews.Any(p => Here(p.Preview.MachineId, p.Preview.LaneId) && FleetSlotArrival.IsAfter(Utc(p.Preview.CapturedAt), p.Preview.Arrival, stop.At, stop.Arrival))
                && !settled.Lanes.Any(l => Here(l.Report.MachineId, l.Report.SlotId) && FleetSlotArrival.IsAfter(l.Report.CapturedAt, l.Report.Arrival, stop.At, stop.Arrival))
                && !(AssignedTo(lane) is { FromHeartbeat: false } next && next.AssignedAt > stop.At);
        }

        /// <summary>
        /// True when the slot got its present card after the inventory was taken, so the inventory shows the previous run.
        /// A heartbeat from the same sample that already had the card shows otherwise, but only for the slot it is about.
        /// </summary>
        private bool ReferenceIsOld(string lane)
        {
            if (Machine.InventoryAt?.UtcDateTime is not DateTime taken) return false;
            var slot = SlotFor(lane);
            // An entry under a lane name is about whichever slot had that name then, and this one took it later.
            if (!StationLogic.Same(slot, lane) && ReportOf(lane, out _)?.NamedSince > taken) return true;
            bool Here(string machineId, string laneId) => SameMachine(machineId, Machine.Key) && (StationLogic.Same(laneId, slot) || StationLogic.Same(laneId, lane));
            var evidence = settled.AllLeases.Where(l => Here(l.MachineId, settled.Names.SlotOf(l)))
                .Select(l => new FleetSlotEvidence(Utc(l.AcquiredAt), FleetSlotSource.Lease, l.TaskId, Utc(l.ExpiresAt)))
                .Concat(assignments.Where(a => a.StartKnown && Here(a.MachineName, a.LaneId))
                    .Select(a => new FleetSlotEvidence(a.AssignedAt, FleetSlotSource.Claim, a.TaskId)))
                // Every heartbeat counts and not only the last, since a card can come back after other work.
                .Concat(settled.EveryBeat.Where(b => Here(b.MachineId, settled.Names.SlotOf(b.MachineId, b.Lane, b.Card, b.At)))
                    .Select(b => b.Evidence))
                .ToList();
            var beatHere = observedCard is not null && StationLogic.Same(observedSlot, slot);
            if (beatHere && Machine.SampleAt is DateTimeOffset beatAt)
                evidence.Add(new(beatAt.UtcDateTime, FleetSlotSource.Heartbeat, observedCard));
            // The store has settled which of several statements with one time counts, so its answer comes last.
            evidence.AddRange(settled.Sent.Where(p => Here(p.MachineId, p.LaneId) && (p.TaskId is not null || p.CardCleared))
                .Select(p => new FleetSlotEvidence(Utc(p.TaskIdAt ?? p.CapturedAt), FleetSlotSource.Sent, p.TaskId)));

            if (HolderOf(lane) is { } holder && Utc(holder.AcquiredAt) > taken) return true;
            // The store knows statements that newer ones have replaced here.
            if (settled.Previews.Any(p => Here(p.Preview.MachineId, p.Preview.LaneId) && p.Preview.CardSince is DateTime since && Utc(since) > taken)) return true;
            // A known claim starts a new run even of the same card. A card first seen since then has nothing that ties it to
            // the inventory either.
            return FleetSlotCard.At(evidence, utcNow + ClockSkew).Since > taken;
        }

        /// <summary>
        /// The lanes known only from a fresh heartbeat that another lane's has replaced on the PC. Each is a worker, unless
        /// it reports for itself, a newer inventory leaves it out, or the slot was given to other work since.
        /// </summary>
        public IEnumerable<FleetSlotAssignment> BeatLanes() => Machine.SlotBeatsExpired ? [] : assignments.Where(a => a.FromHeartbeat && SameMachine(a.MachineName, Machine.Name)
                && utcNow - a.AssignedAt <= FleetBoardComposer.QuietAfter)
            .GroupBy(a => SlotFor(a.LaneId), StringComparer.OrdinalIgnoreCase).Select(slot => slot.MaxBy(a => a.AssignedAt)!)
            .Where(a => !StationLogic.Same(SlotFor(a.LaneId), observedSlot) && !Taken(a.LaneId) && HolderOf(a.LaneId) is null
                && ReferenceEquals(AssignedTo(a.LaneId), a)
                && (Machine.Lanes.Count == 0 || a.AssignedAt > Machine.InventoryAt?.UtcDateTime
                    || Machine.Lanes.Any(l => StationLogic.Same(SlotFor(l.Name), SlotFor(a.LaneId)) && FleetBoardComposer.LaneIsRunning(l.State))));

        /// <summary>
        /// The processes that a card was assigned to, as far as the count of their engine leaves
        /// room for them after every worker that is known otherwise. A count gives no slot id, so the assignment does.
        /// </summary>
        public (string Engine, string Lane)[] AssignedProcesses()
        {
            // A report that went quiet stands for no process, unless something else shows that its lane still runs.
            var known = settled.Lanes.Select(l => l.Report).Where(r => SameMachine(r.MachineId, Machine.Key) && IsFresh(r, utcNow)).Select(r => (Slot: r.SlotId, r.Engine))
                .Concat(settled.Leases.Where(l => SameMachine(l.MachineId, Machine.Key) && FleetBoardComposer.IsActiveLease(l, utcNow))
                    .Select(l => (Slot: settled.Names.SlotOf(l), Engine: (string?)l.Provider)))
                .Concat(Machine.Lanes.Where(l => FleetBoardComposer.LaneIsRunning(l.State)).Select(l => (Slot: SlotFor(l.Name), Engine: (string?)null)))
                .Concat(BeatLanes().Select(a => (Slot: SlotFor(a.LaneId), Engine: (string?)null)))
                .Concat(BeatLane is string lane && Machine.CurrentCardId is not null ? [(Slot: SlotFor(lane), Engine: (string?)null)] : [])
                .GroupBy(k => k.Slot, StringComparer.OrdinalIgnoreCase)
                .Select(slot => (Slot: slot.Key, Engine: slot.Select(k => k.Engine).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)))).ToArray();
            var counted = FleetBoardComposer.ProcessLanes(Machine).ToArray();
            var assigned = assignments.Where(a => SameMachine(a.MachineName, Machine.Name) && FleetBoardComposer.ProcessEngine(a.LaneId) is not null
                    && !Taken(a.LaneId) && ReferenceEquals(AssignedTo(a.LaneId), a))
                .OrderBy(a => counted.Any(l => StationLogic.Same(l.Lane, a.LaneId)) ? 0 : 1).ThenByDescending(a => a.AssignedAt).ThenBy(a => a.LaneId, StringComparer.OrdinalIgnoreCase)
                .Select(a => (FleetBoardComposer.ProcessEngine(a.LaneId)!, a.LaneId));
            return [.. FleetBoardComposer.UnmatchedProcesses(Machine, known, assigned)];
        }

        private bool Taken(string lane) => SlotReports(lane) || settled.Names.Candidates(Machine.Name, lane).Length > 0
            || settled.ReplacedSlots.Contains(SlotKey(Machine.Name, lane));

        public FleetLaneReport? ReportOf(string lane, out bool shared) =>
            settled.Names.InInventory(Machine, lane, Machine.CurrentCardId, settled.Leases, out shared);

        private FleetTaskLeaseView? HolderOf(string lane) => NewestLease(settled.Leases, l => SameMachine(l.MachineId, Machine.Name)
            && StationLogic.Same(settled.Names.SlotOf(l), SlotFor(lane)) && Utc(l.ExpiresAt) > utcNow);

        public FleetSlotAssignment? AssignedTo(string lane) =>
            NewestAssignment(assignments, a => SameMachine(a.MachineName, Machine.Name)
                && (StationLogic.Same(a.LaneId, lane) || StationLogic.Same(a.LaneId, SlotFor(lane))));

        // One slot runs one lane. A lease on it, or a card assigned to it later, outranks a heartbeat about other work,
        // which would be a second worker. An edit can date an assignment too late, so then only a quiet heartbeat loses.
        private bool LostToOtherWork()
        {
            if (FleetLaneReportSet.BeatLane(Machine) is not string lane) return false;
            if (!StationLogic.Same(lane, Machine.WorktreeBranch) && FleetBoardComposer.ProcessLanes(Machine).Count() > 1) return false;
            var reported = Machine.CurrentCardId;
            if (HolderOf(lane) is { } holder)
                return reported is null ? Utc(holder.AcquiredAt) > Machine.SampleAt?.UtcDateTime : reported != holder.TaskId;
            return AssignedTo(lane) is { } next && next.TaskId != reported
                && Machine.SampleAt?.UtcDateTime is DateTime sampled && next.AssignedAt > sampled
                && (next.StartKnown || reported is not null && utcNow - sampled > FleetBoardComposer.QuietAfter);
        }

        // A preview captured later that has another card, or whose sender cleared the card, shows that the slot has moved on.
        private bool LostToNewerPreview() => Machine.CurrentCardId is int card
            && FleetLaneReportSet.BeatLane(Machine) is string lane && HolderOf(lane) is null
            && settled.Previews.Any(p => ShowsOtherWork(p.Preview, p.ProjectId, card)
                && SameMachine(p.Preview.MachineId, Machine.Name) && StationLogic.Same(p.Preview.LaneId, lane)
                && InWindow(p.Preview.CapturedAt, utcNow) && Machine.SampleAt is DateTimeOffset at
                && FleetSlotArrival.IsAfter(Utc(p.Preview.CapturedAt), p.Preview.Arrival, at.UtcDateTime, SampleArrival(Machine)));

        private bool ShowsOtherWork(FleetWorkPreviewView preview, int? project, int card)
        {
            var text = FleetBoardComposer.CardInText(preview, id => cardProject(id) is not null);
            if (preview.CardCleared)
                return text is null && Parse(preview) is null && Utc(preview.TaskIdAt ?? preview.CapturedAt) > Machine.SampleAt?.UtcDateTime;
            if (preview.TaskId is int stored && !preview.CardFromText && project is not null && project == cardProject(stored) && project != cardProject(card)) return true;
            // Within one project a stored card can be left over, so the text comes before it.
            var shown = preview.TaskIdSent ? preview.TaskId ?? text : text ?? preview.TaskId;
            return shown is int other && other != card && project is not null && project == cardProject(other) && project == cardProject(card);
        }
    }

    private static FleetSlotAssignment? NewestAssignment(
        IEnumerable<FleetSlotAssignment> assignments, Func<FleetSlotAssignment, bool> match) =>
        assignments.Where(match).OrderByDescending(a => a.AssignedAt).ThenByDescending(a => a.TaskId).FirstOrDefault();

    /// <summary>
    /// Tells which physical slot a lane name means. Leases, heartbeats, assignments and inventories may use the slot id or
    /// the name the lane reports, and lanes of two projects can have one name. Then the card of that evidence decides.
    /// </summary>
    /// <param name="apart">
    /// Given while lanes that changed slots are still listed twice, so the newest of equals is meant. It is true for two
    /// reports that are different lanes instead.
    /// </param>
    /// <param name="before">The names while reports that newer work has replaced since were still listed.</param>
    private sealed class LaneNames(
        IReadOnlyList<FleetLaneReport> reports, HashSet<string> occupied, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyList<FleetSlotAssignment> assignments, Func<int?, int?> cardProject, DateTime utcNow,
        Func<FleetLaneReport, FleetLaneReport, bool>? apart = null, LaneNames? before = null)
    {
        /// <summary>The reports from a slot, or when nothing reports from a slot of that id, those that use it as their name.</summary>
        public FleetLaneReport[] Candidates(string machineId, string laneId) => Matching(reports, occupied, machineId, laneId);

        /// <summary>The one report meant by this name in evidence about this card, or null when none or several fit.</summary>
        /// <param name="at">When the evidence used the name. A slot that took the name later is not meant by it.</param>
        public FleetLaneReport? Find(string machineId, string laneId, int? card, DateTime? at = null)
        {
            var found = Candidates(machineId, laneId);
            // The id of the slot itself holds at any time, and its name only since it took it.
            if (at is DateTime used) found = [.. found.Where(r => InSlot(r, machineId, laneId) || !(r.NamedSince > used))];
            if (found.Length < 2) return found.FirstOrDefault();
            if (card is not null)
            {
                var stated = found.Where(r => r.TaskId == card).ToArray();
                if (stated.Length == 0) stated = found.Where(r => r.TaskId is null && AssignedCard(r) == card).ToArray();
                if (stated.Length == 0) stated = found.Where(r => !HasOtherWork(r, card)).ToArray();
                if (stated.Length > 0) found = stated;
            }
            if (found.Length == 1) return found[0];
            if (apart is null || found.Select(StatedProject).Distinct().Count() != 1) return null;
            var newest = found.Aggregate((a, b) => IsLater(a, b) ? a : b);
            return found.Any(r => !ReferenceEquals(r, newest) && apart(r, newest)) ? null : newest;
        }

        public bool Means(FleetLaneReport report, string machineId, string laneId, int? card, DateTime? at = null) =>
            InSlot(report, machineId, laneId) || Find(machineId, laneId, card, at) is { } found && InSlot(report, found.MachineId, found.SlotId);

        public bool Means(FleetLaneReport report, FleetTaskLeaseView lease) => Means(report, lease.MachineId, lease.LaneId, lease.TaskId, Utc(lease.AcquiredAt));

        public string SlotOf(FleetTaskLeaseView lease) => SlotOf(lease.MachineId, lease.LaneId, lease.TaskId, Utc(lease.AcquiredAt));

        /// <summary>
        /// The slot a name means, also when the work under that name replaced the report that gave it. The name itself
        /// when nothing tells.
        /// </summary>
        public string SlotOf(string machineId, string laneId, int? card, DateTime? at = null) =>
            (before?.Find(machineId, laneId, card, at) ?? Find(machineId, laneId, card, at))?.SlotId ?? laneId;

        /// <summary>
        /// The report behind a lane of the PC inventory. An inventory gives no card, so a lease or heartbeat under the same
        /// name has to tell which lane is meant. <paramref name="shared"/> is true when several fit and neither does.
        /// </summary>
        public FleetLaneReport? InInventory(
            TeamMachine machine, string lane, int? beatCard, IReadOnlyList<FleetTaskLeaseView> live, out bool shared)
        {
            var found = Candidates(machine.Name, lane);
            shared = false;
            if (found.Length < 2) return found.FirstOrDefault();
            var meant = live.Where(l => SameMachine(l.MachineId, machine.Name) && StationLogic.Same(l.LaneId, lane) && Utc(l.ExpiresAt) > utcNow)
                .Select(l => (int?)l.TaskId).Append(StationLogic.Same(machine.WorktreeBranch, lane) ? beatCard : null)
                .Where(card => card is not null).Distinct().Select(card => Find(machine.Name, lane, card)).OfType<FleetLaneReport>()
                .Concat(found.Where(r => r.TaskId is not null && r.TaskId == beatCard && StationLogic.Same(machine.WorktreeBranch, r.SlotId)))
                .Distinct(ReferenceEqualityComparer.Instance).ToArray();
            shared = meant.Length != 1;
            return shared ? null : (FleetLaneReport)meant[0]!;
        }

        private int? AssignedCard(FleetLaneReport report) => Assignment(report)?.TaskId;

        private FleetSlotAssignment? Assignment(FleetLaneReport report) =>
            NewestAssignment(assignments, a => InSlot(report, a.MachineName, a.LaneId));

        private FleetTaskLeaseView? OwnLease(FleetLaneReport report) =>
            NewestLease(leases, l => InSlot(report, l.MachineId, l.LaneId) && Utc(l.ExpiresAt) > utcNow);

        private bool HasOtherWork(FleetLaneReport report, int? card) => report.TaskId is not null
            || report.ProjectId is int project && project != cardProject(card)
            || OwnLease(report) is not null || AssignedCard(report) is not null;

        private int? StatedProject(FleetLaneReport report) => cardProject(report.TaskId) ?? report.ProjectId
            ?? OwnLease(report)?.ProjectId ?? Assignment(report)?.ProjectId;
    }

    /// <summary>What a preview's text says about its lane, for the store. It accepts and rejects a first line as the boards do.</summary>
    internal static (string? LaneName, bool HeaderSent, int? TaskId, int? ProjectId, int? TextTaskId) StatedBy(
        FleetSlotEvent item, string? summary, string? terminal, string? diff, IReadOnlyDictionary<int, int> cardProjects)
    {
        var preview = Accepted(new(0, "", "", item.TaskIdSent ? item.TaskId : null, "text", summary, terminal, diff, null, false, item.ReportedAt, "") { TaskIdSent = item.TaskIdSent },
            id => cardProjects.TryGetValue(id, out var project) ? project : null);
        var report = Parse(preview);
        return (report?.LaneName, report?.HasHeader == true, report?.TaskId, report?.ProjectId, FleetBoardComposer.CardInText(preview, cardProjects.ContainsKey));
    }

    // A rejected sample cannot supply the branch, slot or status to another lane.
    private static TeamMachine WithoutHeartbeat(TeamMachine machine) => machine with
    {
        HeartbeatSlot = null, LaneSent = null, CurrentCardId = null, WorktreeBranch = null, GitBranch = null, EngineStatus = null
    };

    /// <summary>Compare captures and their deliveries before falling back to the slot id for indistinguishable legacy records.</summary>
    private static bool IsLater(FleetLaneReport a, FleetLaneReport b)
    {
        if (a.CapturedAt != b.CapturedAt || a.Arrival is not null && b.Arrival is not null && a.Arrival != b.Arrival)
            return FleetSlotArrival.IsAfter(a.CapturedAt, a.Arrival, b.CapturedAt, b.Arrival);
        if (a.NamedSince is DateTime aSince && b.NamedSince is DateTime bSince && aSince != bSince)
            return aSince > bSince;
        return StringComparer.OrdinalIgnoreCase.Compare(a.SlotId, b.SlotId) < 0;
    }

    /// <summary>The card of a PC heartbeat, when it exists. Its status text counts when no existing card id was sent.</summary>
    private static int? BeatCard(TeamMachine machine, Func<int, int?> cardProject) =>
        machine.CurrentCardId is int sent && cardProject(sent) is not null ? sent
        : FleetBoardComposer.LastCard(machine.EngineStatus, id => cardProject(id) is not null);

    /// <summary>
    /// The lane a PC heartbeat describes: the one it names, else the one that the store found it to be about, else the only
    /// one running, else the only process.
    /// </summary>
    internal static string? BeatLane(TeamMachine machine)
    {
        if (machine.LaneSent is string physicalSlot) return physicalSlot;
        var name = machine.WorktreeBranch;
        if (!string.IsNullOrWhiteSpace(name) && !IsBranchName(machine, name)) return name;
        return machine.SlotBeats.FirstOrDefault(b => b.IsUnnamed && NamesLane(machine, b.LaneName) && Utc(b.At) == machine.SampleAt?.UtcDateTime)?.LaneName
            ?? OnlyRunning(machine)
            ?? (machine.Lanes.Any(l => FleetBoardComposer.LaneIsRunning(l.State)) ? null
                : FleetBoardComposer.ProcessLanes(machine).Select(l => l.Lane).ToArray() is [var process] ? process : null)
            ?? Unresolved(name);
    }

    // A name without a slash that some lane gives as its branch can still be a lane's own, when nothing else tells whose it is.
    private static string? Unresolved(string? name) => string.IsNullOrWhiteSpace(name) || name.Contains('/') ? null : name;

    /// <summary>When the heartbeat that the PC shows reached the hub, when the store knows.</summary>
    internal static FleetSlotArrival? SampleArrival(TeamMachine machine) => machine.SlotBeats.SelectMany(b => b.Earlier.Append(b))
        .Where(b => Utc(b.At) == machine.SampleAt?.UtcDateTime).Select(b => b.Arrival).Max();

    /// <summary>
    /// The lane of an earlier heartbeat. A process count was only about its own time, so without a slot from the store or an
    /// inventory with one running lane, a heartbeat that named none tells nothing now.
    /// </summary>
    private static string? BeatLane(TeamMachine machine, FleetSlotBeat beat) =>
        beat.HasPhysicalSlot || NamesLane(machine, beat.LaneName) ? beat.LaneName : OnlyRunning(machine) ?? Unresolved(beat.LaneName);

    private static bool NamesLane(TeamMachine machine, string name) => name.Length > 0 && !IsBranchName(machine, name);

    /// <summary>True when a heartbeat's name is a Git branch and tells no lane. A slot that the sender gave as such, or a lane that the PC lists, is one.</summary>
    internal static bool IsBranchName(TeamMachine machine, string name) => !StationLogic.Same(machine.LaneSent, name)
        && !machine.Lanes.Any(l => StationLogic.Same(l.Name, name)) && IsBranchName(name, machine.ReportedBranches);

    /// <summary>
    /// True for a name that is a branch wherever no lane is known to have it: one with a slash, a default branch, or the
    /// branch that a lane of the PC reports, unless it looks like a slot id.
    /// </summary>
    /// <param name="reported">The branches that the PC's lanes give in their first lines.</param>
    internal static bool IsBranchName(string name, IEnumerable<string?> reported) => name.Contains('/')
        || StationLogic.Same(name, "main") || StationLogic.Same(name, "master") || !SlotName().IsMatch(name) && reported.Any(b => StationLogic.Same(b, name));

    /// <summary>
    /// The PCs with the slot that their heartbeat gives where the views look for it, and with the branches that their lanes
    /// report. Every view reads its machines through this first.
    /// </summary>
    internal static IReadOnlyList<TeamMachine> Named(
        IReadOnlyList<TeamMachine> machines, IReadOnlyList<FleetWorkPreviewView> previews, Func<int, int?> cardProject, DateTime utcNow) =>
        [.. machines.Select(machine =>
        {
            if (machine.IsVm) return machine;
            if (machine.LaneSent is string lane && !StationLogic.Same(machine.WorktreeBranch, lane))
                machine = machine with { WorktreeBranch = lane, GitBranch = machine.WorktreeBranch };
            var local = previews.Where(p => SameMachine(p.MachineId, machine.Key) && InWindow(p.CapturedAt, utcNow)).ToArray();
            var reports = local.Select(p => Parse(Accepted(p, cardProject))).OfType<FleetLaneReport>().ToArray();
            return machine with
            {
                ReportedBranches = [.. reports.Select(r => r.Branch).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(branch => !local.Any(p => StationLogic.Same(p.LaneId, branch)) && !reports.Any(r => StationLogic.Same(r.LaneName, branch)))]
            };
        })];

    private static string? OnlyRunning(TeamMachine machine) =>
        machine.Lanes.Where(l => FleetBoardComposer.LaneIsRunning(l.State)).Select(l => l.Name).ToArray() is [var only] ? only : null;

    /// <summary>Every card a PC heartbeat names, so the caller can look up their projects.</summary>
    public static IEnumerable<int> HeartbeatCards(IEnumerable<TeamMachine> machines) =>
        machines.SelectMany(m => m.SlotBeats.SelectMany(b => b.Earlier.Append(b)).Select(b => b.CardId)
            .Append(m.CurrentCardId).Concat(FleetBoardComposer.CardNumbers(m.EngineStatus).Select(id => (int?)id))).OfType<int>();

    /// <summary>
    /// A PC keeps one heartbeat, so lanes overwrite each other's. Beside lane reports it is used only when it
    /// names a lane that none of those reports describe. The card may be the same, since lanes can share one.
    /// </summary>
    private static bool NamesAnotherLane(TeamMachine machine, FleetLaneReport[] reports, DateTime utcNow)
    {
        if (machine.LaneSent is string physicalSlot)
            return !reports.Any(r => InSlot(r, machine.Name, physicalSlot));
        var name = machine.WorktreeBranch;
        var card = machine.CurrentCardId;
        bool Listed(string lane) => machine.Lanes.Any(l => StationLogic.Same(l.Name, lane));
        // A heartbeat with a Git branch, or without a name, is about the only running slot.
        // Only the slot tells whether that is a reporting one, since two workers can share a card and a branch.
        var about = BeatLane(machine);
        if (string.IsNullOrWhiteSpace(name) || IsBranchName(machine, name) && !StationLogic.Same(about, name))
        {
            if (about is not string only || reports.Any(r => IsLane(r, machine.Name, only))) return false;
            // A counted process has no slot id. It is a reporting lane's, unless each of those has gone quiet on another card or
            // runs another engine. A lane of another engine that is fresh and on this card can still be the one that sent it.
            var engine = FleetBoardComposer.ProcessEngine(only);
            return Listed(only) || card is not null && reports.All(r =>
            {
                var onAnother = r.TaskId is int other ? other != card : r.CardCleared;
                var runsAnother = engine is not null && r.Engine is not null && !StationLogic.Same(r.Engine, engine);
                return runsAnother ? onAnother || !IsFresh(r, utcNow) : onAnother && !IsFresh(r, utcNow);
            });
        }
        if (reports.Any(r => IsLane(r, machine.Name, name))) return false;
        // A slot can be called like another one's branch, and a report without its header does not give its branch. The name
        // is then that report's lane unless the cards show two workers.
        return Listed(name) || !reports.Any(r => (StationLogic.Same(r.Branch, name) || !r.HasHeader && !SlotName().IsMatch(name))
            && !(card is not null && r.TaskId is not null && r.TaskId != card));
    }

    /// <summary>
    /// Every current lane with its project, for views that cover the whole fleet. It also lists observed work that sends
    /// no report, under the project that the boards give it, or under none. A bare process count names no lane.
    /// </summary>
    public static IReadOnlyList<FleetPlacedLane> Place(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow,
        IReadOnlyList<TeamMachine>? machines = null, IReadOnlyList<FleetSlotAssignment>? assignments = null,
        IReadOnlyCollection<string>? knownMachines = null)
    {
        int? CardProject(int id) => cardProjects.TryGetValue(id, out var owner) ? owner
            : leases.FirstOrDefault(l => l.TaskId == id)?.ProjectId;
        machines = Named(machines ?? [], previews, CardProject, utcNow);
        var settled = Settle(previews, leases, machines, CardProject, machineProjects, assignments ?? [], utcNow, knownMachines ?? []);
        var observed = new Dictionary<string, FleetPlacedLane>(StringComparer.OrdinalIgnoreCase);

        // One row per slot. The first source to give a field wins, and a source about another card adds nothing.
        var cleared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string machineId, string lane, int? project, DateTime at, int? card, string? engine, params string?[] texts) =>
            AddWork(machineId, lane, project, at, card, engine, PullIn(texts));

        void AddWork(string machineId, string lane, int? project, DateTime at, int? card, string? engine, (int? Number, string[] Urls) work)
        {
            if (cleared.Contains(SlotKey(machineId, lane))) card = null;
            var (pull, urls) = work;
            var key = SlotKey(machineId, lane);
            if (!observed.TryGetValue(key, out var known))
            {
                observed[key] = new(new(machineId, lane, lane, engine, pull, null, card, null, null, at, HasHeader: false, PullUrl: urls is [var url] ? url : null)
                    { CardCleared = cleared.Contains(key), PullUrls = urls }, project);
                return;
            }
            var report = known.Report;
            if (report.TaskId is int shown && card is int other && shown != other) return;
            if (report.PullUrls.Count > 0 || pull is null || (report.PullNumber ?? pull) != pull) urls = [.. report.PullUrls];
            observed[key] = known with
            {
                Report = report with
                {
                    TaskId = report.TaskId ?? card, Engine = report.Engine ?? engine,
                    PullNumber = report.PullNumber ?? pull,
                    PullUrl = urls is [var address] ? address : null, PullUrls = urls
                }
            };
        }

        var pcs = machines.Where(m => !m.IsVm && StationLogic.Ready(m))
            .Select(m => new PcSlots(m, settled, CardProject, machineProjects, utcNow)).ToArray();
        // A lane that said it has no card gets none from a claim or heartbeat from before that.
        foreach (var (preview, _) in settled.Previews.Where(p => p.Preview.CardCleared && InWindow(p.Preview.CapturedAt, utcNow) && IsPlain(settled, p.Preview)))
            if (!settled.Assignments.Any(a => FleetSlotId.Same(a.MachineName, a.LaneId, preview.MachineId, preview.LaneId)
                    && a.AssignedAt > Utc(preview.TaskIdAt ?? preview.CapturedAt)))
                cleared.Add(SlotKey(preview.MachineId, preview.LaneId));
        var active = settled.Leases.Where(l => FleetBoardComposer.IsActiveLease(l, utcNow)).OrderByDescending(l => l.AcquiredAt).ThenByDescending(l => l.TaskId).ToArray();
        foreach (var pc in pcs)
        {
            var machine = pc.Machine;
            var at = machine.SampleAt?.UtcDateTime ?? utcNow;
            var beatFresh = utcNow - at <= FleetBoardComposer.QuietAfter;
            // Reports are listed already, and an ambiguous name belongs to one of them.
            bool Listed(string lane) => pc.SlotReports(lane) || settled.Names.Candidates(machine.Name, lane).Length > 0
                || settled.ReplacedSlots.Contains(SlotKey(machine.Name, lane));
            void AddHere(string lane, DateTime seen, int? card, string? engine, params string?[] texts)
            {
                if (Listed(lane)) return;
                Add(machine.Key, pc.SlotFor(lane), pc.Owner(lane, out _), seen, card, engine, texts);
            }

            // Of several leases on one slot the newest holds it, as on the boards.
            foreach (var lease in active.Where(l => SameMachine(l.MachineId, machine.Key)))
                AddHere(lease.LaneId, Utc(lease.HeartbeatAt), lease.TaskId, string.IsNullOrWhiteSpace(lease.Provider) ? null : lease.Provider);
            var local = settled.Lanes.Select(l => l.Report).Where(r => SameMachine(r.MachineId, machine.Key)).ToArray();
            // As on the boards, the PC's newest heartbeat is one of the reporting lanes' unless it is certainly another's.
            var another = local.Length == 0 || NamesAnotherLane(machine, local, utcNow);
            if (beatFresh && another && pc.BeatLane is string about && pc.BeatProject is not null)
                AddHere(about, at, machine.CurrentCardId, null);
            foreach (var beat in pc.BeatLanes())
                AddHere(beat.LaneId, beat.AssignedAt, beat.TaskId, null);

            // Text that belongs to another project's card says nothing about the lane's present work.
            var plain = settled.Previews.Where(p => SameMachine(p.Preview.MachineId, machine.Name) && InWindow(p.Preview.CapturedAt, utcNow)
                && IsPlain(settled, p.Preview) && p.ProjectId == pc.Owner(p.Preview.LaneId, out _)).Select(p => p.Preview).ToArray();
            foreach (var preview in plain)
            {
                if (Listed(preview.LaneId)) continue;
                var captured = Utc(preview.CapturedAt);
                if (!FleetBoardComposer.PreviewLaneIsCurrent(machine, preview, utcNow) && !active.Any(l => l.TaskId == preview.TaskId
                    && Utc(l.AcquiredAt) <= captured && FleetSlotId.Same(l.MachineId, l.LaneId, preview.MachineId, preview.LaneId))) continue;
                var slot = pc.SlotFor(preview.LaneId);
                var projectId = pc.Owner(slot, out _);
                var inventory = machine.Lanes.FirstOrDefault(l => StationLogic.Same(pc.SlotFor(l.Name), slot));
                var reference = inventory is not null && FleetBoardComposer.LaneIsRunning(inventory.State) ? inventory.Reference : null;
                var ownsBeat = another && pc.BeatLane is string beatSlot && StationLogic.Same(pc.SlotFor(beatSlot), slot)
                    && (machine.CurrentCardId is null || machine.CurrentCardId == (preview.TaskId ?? preview.HolderId))
                    && (pc.BeatProject is null || pc.BeatProject == projectId);
                var identity = FleetBoardComposer.ObservedIdentity(slot, machine, preview, ownsBeat, reference, utcNow - captured > FleetBoardComposer.QuietAfter);
                AddWork(machine.Key, slot, projectId, captured, preview.TaskId is int stored && CardProject(stored) is not null ? stored : null,
                    null, (identity.PullNumber, [.. identity.PullUrls]));
            }
            foreach (var lane in machine.Lanes.Where(l => FleetBoardComposer.LaneIsRunning(l.State)))
                AddHere(lane.Name, at, null, null, lane.Reference);
            foreach (var lane in machine.Lanes.Where(l => FleetBoardComposer.LaneIsRunning(l.State)))
                if (pc.AssignedTo(lane.Name) is { } claim && claim.ProjectId == pc.Owner(lane.Name, out _))
                    AddHere(lane.Name, at, claim.TaskId, null);

            // A process count names no lane, but a card can have been assigned to the slot that it stands for.
            foreach (var (engine, lane) in pc.AssignedProcesses())
                if (pc.AssignedTo(lane) is { } claim && claim.ProjectId == pc.Owner(lane, out _))
                    AddHere(lane, at, claim.TaskId, engine);

            if (!beatFresh) continue;
            if (!another || pc.BeatLane is string named && Listed(named)) continue;
            var works = machine.CurrentCardId is not null
                || machine.EngineStatus is string status && FleetBoardComposer.TryPull(status, out var _, out var _)
                || !string.IsNullOrWhiteSpace(machine.WorktreeBranch) && FleetBoardComposer.ProcessLanes(machine).Any();
            if (pc.BeatLane is string beatLane)
            {
                if (works || observed.ContainsKey(SlotKey(machine.Name, pc.SlotFor(beatLane))))
                    AddHere(beatLane, at, machine.CurrentCardId, null, machine.EngineStatus);
                continue;
            }
            // A heartbeat for no particular lane is one more worker only when no lane listed for its project can be the one it means.
            if (!works) continue;
            var project = pc.BeatProject ?? (machineProjects.TryGetValue(machine.Name, out var only) ? only : null);
            var card = pc.BeatProject is null ? null : machine.CurrentCardId;
            var possible = project is null ? [] : observed.Values.Where(l => SameMachine(l.Report.MachineId, machine.Name) && l.ProjectId == project
                && (card is null || l.Report.TaskId is null || l.Report.TaskId == card)).ToArray();
            if (possible.Length > 1) continue;
            Add(machine.Key, possible.Length == 1 ? possible[0].Report.SlotId : machine.WorktreeBranch ?? "heartbeat",
                project, at, machine.CurrentCardId, null, machine.EngineStatus);
        }
        // A VM or a PC that is not observed has no heartbeat or inventory here, only its leases and previews.
        foreach (var lease in active.Where(l => !pcs.Any(pc => SameMachine(pc.Machine.Key, l.MachineId))))
        {
            if (settled.Names.Candidates(lease.MachineId, lease.LaneId).Length > 0) continue;
            Add(lease.MachineId, settled.Names.SlotOf(lease), CardProject(lease.TaskId) ?? lease.ProjectId, Utc(lease.HeartbeatAt), lease.TaskId,
                string.IsNullOrWhiteSpace(lease.Provider) ? null : lease.Provider);
        }
        foreach (var (preview, project) in settled.Previews.Where(p => InWindow(p.Preview.CapturedAt, utcNow)
                     && IsPlain(settled, p.Preview) && !pcs.Any(pc => SameMachine(pc.Machine.Key, p.Preview.MachineId))))
            Add(preview.MachineId, preview.LaneId, project, Utc(preview.CapturedAt),
                preview.TaskId is int stored && CardProject(stored) is not null ? stored : null, null,
                preview.SummaryText, preview.OwnTail, preview.DiffSummary);
        return [.. settled.Lanes, .. observed.Values];
    }

    /// <summary>
    /// The address of a lane's pull request. Numbers repeat across repositories, so a link of the card only counts when the
    /// lane itself gives no address, or gives several and this is one of them. Every view decides it here.
    /// </summary>
    internal static string? PullUrlOf(int? pull, string? own, IReadOnlyList<string> stated, IEnumerable<string> cardLinks)
    {
        if (pull is not int number) return null;
        if (own is not null && stated.Count < 2) return PullAddressOf(own);
        var urls = cardLinks.Where(url => MirroredDescription.ItemNumberForUrl(url, "pull") == number.ToString())
            .Select(PullAddressOf).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(url => stated.Count == 0 || stated.Any(s => StationLogic.Same(PullAddressOf(s), url))).ToArray();
        return urls.Length == 1 ? urls[0] : null;
    }

    /// <summary>
    /// The one address of a pull request on GitHub: owner, repository and number, without a fragment or query. Null for any
    /// other address, so no view compares two spellings of one pull request or links to another host.
    /// </summary>
    internal static string? PullAddressOf(string? url)
    {
        if (MirroredDescription.ItemNumberForUrl(url, "pull") is not string number) return null;
        var path = new Uri(url!).AbsolutePath.Trim('/').Split('/');
        return $"https://github.com/{path[0]}/{path[1]}/pull/{number}";
    }

    /// <summary>The first pull request number in these texts of one source, with every address that any of them gives for that number.</summary>
    /// <param name="wanted">A number that counts before the first one, when a text gives an address for it.</param>
    private static (int? Number, string[] Urls) PullIn(IReadOnlyCollection<string?> texts, int? wanted = null)
    {
        foreach (var text in texts)
        {
            if (text is null || !FleetBoardComposer.TryPull(text, out var number, out _)) continue;
            return PullUrlsIn(texts, wanted) is { Length: > 0 } asked ? (wanted, asked) : (number, PullUrlsIn(texts, number));
        }
        return (null, []);
    }

    /// <summary>The previews that may be shown on one project's board.</summary>
    public static IReadOnlyList<FleetWorkPreviewView> PreviewsFor(
        int projectId, IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow,
        IReadOnlyList<TeamMachine>? machines = null, IReadOnlyList<FleetSlotAssignment>? assignments = null) =>
        Settle(previews, leases, Named(machines ?? [], previews, id => cardProjects.TryGetValue(id, out var owner) ? owner : null, utcNow),
            id => cardProjects.TryGetValue(id, out var owner) ? owner : null, machineProjects, assignments ?? [], utcNow, [])
            .Previews.Where(p => p.ProjectId == projectId).Select(p => p.Preview).ToArray();

    /// <summary>True for output that no lane report stands for.</summary>
    private static bool IsPlain(Settled settled, FleetWorkPreviewView preview) => Parse(preview) is null
        && !settled.Lanes.Any(l => InSlot(l.Report, preview.MachineId, preview.LaneId));

    private sealed record Settled(
        IReadOnlyList<FleetPlacedLane> Lanes,
        IReadOnlyList<(FleetWorkPreviewView Preview, int? ProjectId)> Previews,
        IReadOnlyList<FleetTaskLeaseView> Leases,
        HashSet<string> ReplacedSlots,
        HashSet<string> OccupiedSlots,
        LaneNames Names,
        IReadOnlyList<FleetSlotAssignment> Assignments,
        IReadOnlyList<FleetTaskLeaseView> AllLeases,
        IReadOnlyList<FleetWorkPreviewView> Sent,
        IReadOnlyList<FleetTaskLeaseView> Reservations,
        IReadOnlyList<Beat> EveryBeat);

    /// <summary>One stored preview, what it reports, and the lane it is: PC, resolved project and lane name.</summary>
    private sealed record Entry(FleetWorkPreviewView Preview, FleetLaneReport? Report, int? ProjectId, string LaneKey)
    {
        /// <summary>True when a newer heartbeat gave the slot another card, so only the lane is left of the preview.</summary>
        public bool OutputIsOld { get; init; }

        /// <summary>True when that other work has stopped too, so nothing is left of the preview.</summary>
        public bool HasEnded { get; init; }
    }

    /// <summary>
    /// One lane's heartbeat with a card that exists, or without one its statement that it stopped. <c>Current</c> is the PC's
    /// newest, which the boards draw by themselves.
    /// </summary>
    private sealed record Beat(string MachineId, string Lane, int? Card, DateTime At, bool Current)
    {
        /// <summary>True when nothing runs there any more: the lane stopped, or its PC went quiet.</summary>
        public bool Ended => Card is null || Quiet;
        public bool Quiet { get; init; }
        public FleetSlotArrival? Arrival { get; init; }

        /// <summary>True when this counts after the output, also when both have one time.</summary>
        public bool IsAfter(FleetWorkPreviewView preview) => FleetSlotArrival.IsAfter(At, Arrival, Utc(preview.CapturedAt), preview.Arrival);

        public FleetSlotEvidence Evidence => new(At, Card is null ? FleetSlotSource.Stopped : FleetSlotSource.Heartbeat, Card);
    }

    private static Settled Settle(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyList<TeamMachine> machines, Func<int, int?> cardProject,
        IReadOnlyDictionary<string, int> machineProjects, IReadOnlyList<FleetSlotAssignment> assignments, DateTime utcNow,
        IReadOnlyCollection<string> knownMachines)
    {
        // A preview dated in the future comes from a wrong clock. It replaces nothing and says nothing about current work.
        // The card that newer evidence had given the slot at the capture counts like a retained one.
        // A claim that may mean another machine of the same name tells nothing where there is one.
        var kinds = machines.Select(m => m.Key).Concat(previews.Where(p => InWindow(p.CapturedAt, utcNow)).Select(p => p.MachineId))
            .Concat(leases.Select(l => l.MachineId)).Concat(knownMachines).Select(FleetSlotId.Machine).Distinct().ToLookup(FleetSlotId.Name);
        bool HasTwin(string machineId) => kinds[FleetSlotId.Name(FleetSlotId.Machine(machineId))].Count() > 1;
        previews = previews.Where(p => Utc(p.CapturedAt) - utcNow <= ClockSkew)
            .Select(p => HasTwin(p.MachineId) ? p.WithoutInferredClaim() : p)
            .Select(p => p.TaskId is null && p.HolderId is int held && cardProject(held) is not null ? p with { TaskId = p.HolderId, TaskIdAt = p.HolderAt, TaskIdSent = false } : p)
            // Whether a first line is about this work is decided once, before anything reads it.
            .Select(p => Accepted(p, id => cardProject(id))).ToArray();
        int? CardProject(int? card) => card is int id
            ? cardProject(id) ?? leases.FirstOrDefault(l => l.TaskId == id)?.ProjectId : null;
        int? MachineProject(string machineId) =>
            machineProjects.TryGetValue(MachineName(machineId), out var only) ? only : null;

        var beats = machines.Where(m => !m.IsVm).SelectMany(m =>
        {
            var current = BeatLane(m) is string about && m.SampleAt is DateTimeOffset at && BeatCard(m, id => CardProject(id)) is int card
                ? new Beat(m.Key, about, card, at.UtcDateTime, true) { Arrival = SampleArrival(m) } : null;
            return m.SlotBeats.Where(b => !b.Stopped && CardProject(b.CardId) is not null && !StationLogic.Same(b.LaneName, m.WorktreeBranch))
                .Select(b => BeatLane(m, b) is string lane ? new Beat(m.Key, lane, b.CardId, Utc(b.At), false) { Arrival = b.Arrival } : null).OfType<Beat>()
                .Where(b => !(current is not null && StationLogic.Same(b.Lane, current.Lane) && b.At == current.At)).Concat(current is null ? [] : [current]);
        }).ToArray();
        // With the ones that a later heartbeat of the same lane replaced and the stops, so a card that came back is a run of its own.
        var everyBeat = machines.Where(m => !m.IsVm).SelectMany(m => m.SlotBeats.SelectMany(b => b.Earlier.Append(b)
                .Where(e => CardProject(e.CardId) is not null).Select(e => (Beat: e, e.CardId, e.At, e.Arrival)).Concat(b.Stops.Select(stop => (Beat: b, CardId: (int?)null, stop.At, stop.Arrival))))
                .Select(e => BeatLane(m, e.Beat) is string lane ? new Beat(m.Key, lane, e.CardId, Utc(e.At), false) { Quiet = m.SlotBeatsExpired, Arrival = e.Arrival } : null).OfType<Beat>())
            .Concat(beats).DistinctBy(b => (FleetSlotId.Of(b.MachineId, b.Lane), b.Card, b.At, b.Arrival)).OrderBy(b => b.At).ThenBy(b => b.Arrival).ToArray();
        assignments = [.. Typed(assignments), .. beats.Where(b => !b.Current).Select(b =>
            new FleetSlotAssignment(b.Card!.Value, CardProject(b.Card)!.Value, b.MachineId, b.Lane, b.At) { StartKnown = false, FromHeartbeat = true })];

        // A physical slot observed in a heartbeat reserves its own name just as a preview does.
        // A different slot's display name must not attract work addressed to this one.
        var heartbeatSlots = machines.Where(m => !m.IsVm).SelectMany(m => m.SlotBeats.SelectMany(b => b.Earlier.Append(b))
            .Where(b => b.HasPhysicalSlot && InWindow(b.At, utcNow)).Select(b => b.LaneName)
            .Append(m.LaneSent).OfType<string>().Select(lane => SlotKey(m.Key, lane))).ToArray();

        LaneNames Names(IEnumerable<FleetLaneReport> of, HashSet<string> slots,
            Func<FleetLaneReport, FleetLaneReport, bool>? apart = null, LaneNames? before = null) =>
            new([.. of], slots, leases, assignments, CardProject, utcNow, apart, before);

        // A lane that changed slots leaves its last preview behind. Where the PC still ran both slots after it, they are
        // two lanes that use one name. So they are when the old slot still reported after the new one had the name. Neither one card nor one pull request makes them the same worker.
        // An inventory from before the new slot had the lane cannot show both, and one from after it does, however late the
        // old slot's report is.
        // Leases on both slots that were renewed since then show the same without an inventory.
        bool Apart(FleetLaneReport older, FleetLaneReport newer) => IsFresh(older, utcNow) && older.CapturedAt > newer.NamedSince
            || new[] { older, newer }.All(r => NewestLease(leases, l => InSlot(r, l.MachineId, l.LaneId) && FleetBoardComposer.IsActiveLease(l, utcNow)) is { } own
                && own.TaskId == r.TaskId && Utc(own.HeartbeatAt) > (newer.NamedSince ?? newer.CapturedAt))
            || machines.Any(m => !m.IsVm && SameMachine(m.Key, older.MachineId) && m.InventoryAt?.UtcDateTime >= (newer.NamedSince ?? newer.CapturedAt)
                && new[] { older, newer }.All(r => m.Lanes.Any(l =>
                    StationLogic.Same(l.Name, r.SlotId) && FleetBoardComposer.LaneIsRunning(l.State))));

        // A first line can name a card that does not exist, like one that was deleted. The text below it can still name the
        // lane's own. Otherwise the lane's card is unknown.
        FleetLaneReport? Read(FleetWorkPreviewView preview) => Parse(preview) is not { } report ? null
            : report.TaskId is null || CardProject(report.TaskId) is not null ? report
            : TextCard(preview) is int text ? report with { TaskId = text }
            : report with { TaskId = null, HasHeader = false, CardCleared = false };

        var parsed = previews.Select(p => (Preview: p, Report: Read(p))).ToArray();
        LaneNames EveryName()
        {
            var recent = parsed.Where(p => InWindow(p.Preview.CapturedAt, utcNow)).ToArray();
            return Names(recent.Select(p => p.Report).OfType<FleetLaneReport>(),
                recent.Select(p => SlotKey(p.Preview.MachineId, p.Preview.LaneId)).Concat(heartbeatSlots).ToHashSet(StringComparer.OrdinalIgnoreCase), Apart);
        }
        var everyName = EveryName();
        parsed = parsed.Select(p => Dated(p.Preview, p.Report)).ToArray();
        everyName = EveryName();

        var read = parsed.Select(item =>
        {
            var preview = item.Preview;
            if (item.Report is not { } report) return new Entry(preview, null, null, "");
            // A card that the output names says more about its project than what an earlier preview gave.
            if (report is { IsPlain: true, TaskId: null } && TextCard(preview) is not null) report = report with { ProjectId = null };
            var project = CardProject(report.TaskId) ?? report.ProjectId ?? LeaseBehind(report, leases, everyName, utcNow)?.ProjectId;
            if (report.HasHeader)
            {
                // This lane says it has no card, so the stored one is left over.
                project ??= CardProject(BeatOn(preview with { TaskId = null }, report).Card) ?? AssignedProject(preview, report);
            }
            else
            {
                // A cut header leaves the same evidence as a plain preview.
                project ??= PreviewProject(preview, leases, report);
                if (report is { IsPlain: true, TaskId: null } && TextCard(preview) is int text)
                    report = report with { TaskId = text };
                if (report.TaskId is null && SlotLease(preview, leases) is null && !ClearedSince(preview, report)
                    && BeatOn(preview, report).Card is int beat && CardProject(beat) == project)
                    report = report with { TaskId = beat, CardCleared = false };
            }
            return new Entry(preview, report, project, SlotKey(report.MachineId, project + "/" + report.LaneName));
        }).Select(HandOver).ToArray();
        // A lane can move between slots, and the old slot keeps its last preview. Each pair of slots with one lane name is
        // compared, since a third one can have used the name all along. A heartbeat names its slot and not the lane, so a slot
        // known only from one can be the old one but never the new one.
        var lanes = read.Where(e => e.Report is not null).ToLookup(e => e.LaneKey, StringComparer.OrdinalIgnoreCase);
        DateTime Taken(Entry e) => e.Report!.NamedSince ?? e.Report.CapturedAt;
        // A slot that had the name before the old one did is where another lane runs, so one that took it since comes first.
        var movedTo = read.Where(e => e.Report is not null).Select(e => (Old: e, New: lanes[e.LaneKey]
                .Where(f => !f.OutputIsOld && !ReferenceEquals(f, e) && (e.OutputIsOld || IsLater(f.Report!, e.Report!)) && !Apart(e.Report!, f.Report!))
                .OrderBy(f => Taken(f) > Taken(e) ? 0 : 1).ThenBy(Taken).ThenBy(f => f.Report!.Arrival).ThenBy(f => f.Report!.SlotId, StringComparer.OrdinalIgnoreCase).FirstOrDefault()))
            .Where(m => m.New is not null).ToDictionary(m => m.Old, m => m.New!, (IEqualityComparer<Entry>)ReferenceEqualityComparer.Instance);
        bool Moved(Entry e) => movedTo.ContainsKey(e);
        var occupied = read.Where(e => !Moved(e) && InWindow(e.Preview.CapturedAt, utcNow))
            .Select(e => SlotKey(e.Preview.MachineId, e.Preview.LaneId)).Concat(heartbeatSlots).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var settledNames = Names(read.Where(e => e.Report is not null && !Moved(e)).Select(e => e.Report!), occupied);

        var kept = read.Where(e => !e.HasEnded && (e.OutputIsOld || !StartedLater(e, Moved(e)))).ToArray();
        var stated = kept.Where(e => e.Report is not null && !Moved(e) && InWindow(e.Report.CapturedAt, utcNow))
            .Select(e => new FleetPlacedLane(WithLease(e.Report!, leases, settledNames, utcNow), e.ProjectId)).ToArray();
        var statedNames = Names(stated.Select(l => l.Report), occupied);
        var current = stated;
        // Work that replaced a report may still use the name that only this report tied to the slot.
        var names = Names(current.Select(l => l.Report), occupied, before: Names(
            read.Where(e => e.Report is not null && !Moved(e) && InWindow(e.Report.CapturedAt, utcNow)).Select(e => e.Report!), occupied));

        // The slot a lane left is only blocked while that lane still reports from its new slot. That holds too when work that
        // began there before the move had already replaced the old output. Where the store does not know when the new slot took
        // the name, the last report from the old one is all that dates the move.
        var left = read.Where(e => Moved(e) && lanes[e.LaneKey].Any(f => !f.OutputIsOld && InWindow(f.Report!.CapturedAt, utcNow)))
            .Select(e => (Old: e.Report!, New: movedTo[e].Report!, movedTo[e].HasEnded)).ToArray();
        var held = leases.Where(lease =>
        {
            if (StoppedSince(lease)) return false;
            if (left.Any(m => InSlot(m.Old, lease.MachineId, lease.LaneId) && Utc(lease.AcquiredAt) <= (m.New.NamedSince ?? m.Old.CapturedAt))) return false;
            // What is left here is older than the report, so the lane has since moved on to other work.
            var holders = names.Candidates(lease.MachineId, lease.LaneId);
            // Where several slots use the name, a first line without a card does not tell which of them the lease is not about.
            return holders.Length == 0 || !holders.All(r => Contradicts(holders.Length > 1 && r.HasHeader ? r with { CardCleared = false } : r, lease));
        }).ToArray();
        // One slot runs one lane. Of two projects' leases on it the newest holds it, or both boards would show its output.
        string LeaseSlot(FleetTaskLeaseView lease) => SlotKey(lease.MachineId, names.SlotOf(lease)).ToLowerInvariant();
        var liveLeases = held.GroupBy(LeaseSlot, StringComparer.OrdinalIgnoreCase)
            .SelectMany(slot => NewestLease(slot, l => Utc(l.ExpiresAt) > utcNow) is { } holder ? [holder] : slot.ToArray()).ToArray();
        var replaced = left.Where(m => !RunsAgain(m.Old, m.New, m.HasEnded)).Select(m => SlotKey(m.Old.MachineId, m.Old.SlotId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        replaced.ExceptWith(liveLeases.Select(l => SlotKey(l.MachineId, l.LaneId)));

        var settled = new Settled(
            current,
            kept.Where(e => !Moved(e) && !e.OutputIsOld).Select(e => (WithCard(e), e.Report is null ? PreviewProject(e.Preview, liveLeases) : e.ProjectId)).ToArray(),
            liveLeases,
            replaced,
            occupied,
            names,
            assignments.Select(a => a with { LaneId = names.SlotOf(a.MachineName, a.LaneId, a.TaskId, a.AssignedAt), StatedLane = a.LaneId }).ToArray(),
            leases,
            // A first line that states a card dates it like an id does.
            parsed.Select(p => p.Report is { HasHeader: true, TaskId: int stated } && !p.Preview.TaskIdSent
                ? p.Preview with { TaskId = stated, TaskIdAt = p.Preview.CapturedAt } : p.Preview).ToArray(),
            // An older lease on a slot that a newer one holds still reserves its card, but does not run there. Neither does one
            // whose lane has stopped since it was renewed.
            leases.Where(l => Utc(l.ExpiresAt) > utcNow && !liveLeases.Contains(l))
                .Select(l => liveLeases.Any(holder => LeaseSlot(holder) == LeaseSlot(l) && holder.AcquiredAt >= l.AcquiredAt) ? l
                    : StoppedSince(l) ? l with { LaneStopped = true } : null).OfType<FleetTaskLeaseView>().ToArray(),
            everyBeat);
        var observed = machines.Where(m => !m.IsVm).Select(m => new PcSlots(m, settled, id => CardProject(id), machineProjects, utcNow).Machine).ToArray();
        return settled with { Lanes = [.. current.Select(l => l with { Report = WithInventory(l.Report) })] };

        // True when the lane said that it stopped after its lease was last renewed, and nothing shows that it started again.
        bool StoppedSince(FleetTaskLeaseView lease)
        {
            var slot = names.SlotOf(lease);
            if (everyBeat.LastOrDefault(b => FleetSlotId.Same(b.MachineId, names.SlotOf(b.MachineId, b.Lane, b.Card, b.At), lease.MachineId, slot))
                is not { Card: null } stop || stop.At <= Utc(lease.AcquiredAt) || stop.At <= Utc(lease.HeartbeatAt)) return false;
            return !previews.Any(p => FleetSlotId.Same(p.MachineId, p.LaneId, lease.MachineId, slot) && !stop.IsAfter(p) && Utc(p.CapturedAt) >= stop.At)
                && !assignments.Any(a => a.StartKnown && a.AssignedAt > stop.At && FleetSlotId.Same(a.MachineName, names.SlotOf(a.MachineName, a.LaneId, a.TaskId, a.AssignedAt), lease.MachineId, slot));
        }

        // True when an inventory from after the lane moved shows its old slot running and the new one not. That is other work.
        bool RunsAgain(FleetLaneReport old, FleetLaneReport moved, bool ended) => machines.Any(m => !m.IsVm && SameMachine(m.Key, old.MachineId)
            && m.InventoryAt?.UtcDateTime is DateTime taken && taken > (moved.NamedSince ?? moved.CapturedAt) && Runs(m, old)
            && (ended || taken >= moved.CapturedAt && !Runs(m, moved)));

        static bool Runs(TeamMachine machine, FleetLaneReport report) =>
            machine.Lanes.Any(l => StationLogic.Same(l.Name, report.SlotId) && FleetBoardComposer.LaneIsRunning(l.State));

        // The preview with the card settled here, so no view reads its text or its stored card again.
        FleetWorkPreviewView WithCard(Entry entry)
        {
            var preview = entry.Preview;
            var card = entry.Report is null ? PlainCard(preview, SlotLease(preview, liveLeases)?.TaskId)
                : (current.FirstOrDefault(l => InSlot(l.Report, preview.MachineId, preview.LaneId))?.Report ?? entry.Report).TaskId;
            return card == preview.TaskId ? preview : preview with { TaskId = card, TaskIdAt = card is null ? null : Utc(preview.CapturedAt), TaskIdSent = false, CardFromText = entry.Report is null };
        }

        // A bare machine name comes from the text of a claim. Where a PC and a VM have that name, only a lease of the card tells which is meant.
        IEnumerable<FleetSlotAssignment> Typed(IEnumerable<FleetSlotAssignment> claims)
        {
            foreach (var claim in claims)
            {
                if (FleetSlotId.IsTyped(claim.MachineName)) { yield return claim; continue; }
                var lease = leases.FirstOrDefault(l => l.TaskId == claim.TaskId && StationLogic.Same(l.LaneId, claim.LaneId)
                    && StationLogic.Same(FleetSlotId.Name(l.MachineId), claim.MachineName));
                if (lease is not null) yield return claim with { MachineName = FleetSlotId.Machine(lease.MachineId) };
                else if (!HasTwin(claim.MachineName))
                    yield return claim with { MachineName = kinds[FleetSlotId.Name(FleetSlotId.Machine(claim.MachineName))].FirstOrDefault() ?? "pc:" + claim.MachineName };
            }
        }

        // The card of a preview that did not send it is settled against the same dated evidence as in the store, which may
        // not have known all of it. Output on a card that is newer than the slot's lease is a lane of its own.
        (FleetWorkPreviewView Preview, FleetLaneReport? Report) Dated(FleetWorkPreviewView preview, FleetLaneReport? report)
        {
            var captured = Utc(preview.CapturedAt);
            if (!preview.TaskIdSent && preview.TaskIdAt is DateTime sentAt && report?.HasHeader != true)
            {
                bool OnSlot(string machineId, string laneId, int? card, DateTime at) => FleetSlotId.Same(machineId, laneId, preview.MachineId, preview.LaneId)
                    || report is not null && everyName.Means(report, machineId, laneId, card, at);
                // The store has settled which of several statements with one time counts, so its answer comes last.
                var card = FleetSlotCard.At(
                    [.. leases.Where(l => OnSlot(l.MachineId, l.LaneId, l.TaskId, Utc(l.AcquiredAt)))
                        .Select(l => new FleetSlotEvidence(Utc(l.AcquiredAt), FleetSlotSource.Lease, l.TaskId, Utc(l.ExpiresAt))),
                    .. assignments.Where(a => a.StartKnown && OnSlot(a.MachineName, a.LaneId, a.TaskId, a.AssignedAt))
                        .Select(a => new FleetSlotEvidence(a.AssignedAt, FleetSlotSource.Claim, a.TaskId)),
                    .. everyBeat.Where(b => OnSlot(b.MachineId, b.Lane, b.Card, b.At)).Select(b => b.Evidence),
                    new(Utc(sentAt), FleetSlotSource.Sent, preview.TaskId)],
                    captured);
                preview = preview with
                {
                    TaskId = card.Card, TaskIdAt = card.SentAt ?? card.HolderAt, CardSince = card.Card == preview.TaskId ? preview.CardSince : card.Since,
                    RunProjectId = card.Card == preview.TaskId ? preview.RunProjectId : null
                };
                report = Read(preview);
            }
            if (report is null && (preview.CardCleared || CardProject(preview.TaskId) is not null)
                && (preview.TaskIdAt ?? (preview.TaskIdSent ? captured : null)) is DateTime known
                && SlotLease(preview, leases) is { } lease && lease.TaskId != preview.TaskId && Utc(lease.AcquiredAt) < Utc(known))
                report = PlainReport(preview, preview.LaneId);
            return (preview, report);
        }

        // The heartbeats of this slot since the preview, when they show that its run is over: a stop, another card than the
        // output's, a card after the lane said that it had none, or the same card after another one. That stays true when
        // the heartbeat itself has become too old to show a worker.
        Beat? NewRun(FleetWorkPreviewView preview, FleetLaneReport? report, LaneNames byName)
        {
            var since = everyBeat.Where(b => b.IsAfter(preview) && (FleetSlotId.Same(b.MachineId, b.Lane, preview.MachineId, preview.LaneId)
                || report is not null && byName.Means(report, b.MachineId, b.Lane, b.Card, b.At))).ToArray();
            if (since.Length == 0) return null;
            if (since.Any(b => b.Card is null)) return since[^1];
            var shown = (report is null ? PlainCard(preview, since[^1].Card) : report.TaskId)
                ?? (report?.CardCleared ?? preview.CardCleared ? null : BeatOn(preview, report).Card);
            if (shown is null && !(report?.CardCleared ?? preview.CardCleared)) return null;
            return since.Any(b => b.Card != shown) ? since[^1] : null;
        }

        // The lane of a current preview whose slot a newer heartbeat gave to other work, when the boards do not draw it by
        // themselves. This comes before lanes that moved are looked for, since the slot no longer runs the old lane.
        Entry HandOver(Entry entry)
        {
            var (preview, report) = (entry.Preview, entry.Report);
            var captured = Utc(preview.CapturedAt);
            if (NewRun(preview, report, everyName) is not { } beat) return entry;
            bool OnSlot(string machineId, string laneId, int? card, DateTime at) => FleetSlotId.Same(machineId, laneId, preview.MachineId, preview.LaneId)
                || report is not null && everyName.Means(report, machineId, laneId, card, at);
            // A lease goes on over a quiet PC, but a stop from after its last renewal still ended the run that this output shows.
            if (NewestLease(leases, l => OnSlot(l.MachineId, l.LaneId, l.TaskId, Utc(l.AcquiredAt)) && Utc(l.ExpiresAt) > utcNow) is { } holder)
                return everyBeat.Any(b => b.Card is null && b.IsAfter(preview) && b.At > Utc(holder.AcquiredAt) && b.At > Utc(holder.HeartbeatAt)
                    && OnSlot(b.MachineId, b.Lane, null, b.At)) ? entry with { HasEnded = true } : entry;
            if (!InWindow(captured, utcNow)) return entry;
            if (beat.Ended) return entry with { HasEnded = true };
            if (beat.Current && (report is null || utcNow - captured > FleetBoardComposer.QuietAfter)) return entry;
            if (NewestAssignment(assignments, a => a.StartKnown && OnSlot(a.MachineName, a.LaneId, a.TaskId, a.AssignedAt)) is { } next
                && next.TaskId != beat.Card && next.AssignedAt > beat.At) return entry;
            var project = CardProject(beat.Card);
            var lane = report?.LaneName ?? preview.LaneId;
            return entry with
            {
                OutputIsOld = true, ProjectId = project, LaneKey = SlotKey(preview.MachineId, project + "/" + lane),
                Report = new(preview.MachineId, preview.LaneId, lane, null, null, null, beat.Card, null, null, beat.At, HasHeader: false)
                    { IsPlain = true, NamedSince = report?.NamedSince, Arrival = beat.Arrival }
            };
        }

        // True when the sender said that the lane has no card and no heartbeat of this lane came later that could know better.
        bool ClearedSince(FleetWorkPreviewView preview, FleetLaneReport report) => preview.CardCleared && (preview.TaskIdSent
            || !beats.Any(b => b.At >= Utc(preview.TaskIdAt!.Value) && (FleetSlotId.Same(b.MachineId, b.Lane, preview.MachineId, preview.LaneId)
                || everyName.Means(report, b.MachineId, b.Lane, b.Card, b.At))));

        FleetTaskLeaseView? SlotLease(FleetWorkPreviewView preview, IReadOnlyList<FleetTaskLeaseView> from) =>
            NewestLease(from, l => SameMachine(l.MachineId, preview.MachineId)
                && StationLogic.Same(l.LaneId, preview.LaneId) && Utc(l.ExpiresAt) > utcNow);

        // The project a preview's text belongs to, or null when the evidence is missing or contradicts itself.
        int? PreviewProject(FleetWorkPreviewView preview, IReadOnlyList<FleetTaskLeaseView> from, FleetLaneReport? report = null)
        {
            // A run without a card that gave its project keeps it, until other evidence gives the slot a card.
            if (preview.TaskId is null && preview.RunProjectId is int run && TextCard(preview) is null) return run;
            // The sender named this card together with this very text, so nothing about the slot can change it.
            if (preview.TaskIdSent && CardProject(preview.TaskId) is int sent) return sent;
            var lease = SlotLease(preview, from);
            // The same holds while later previews leave the card out, against a lease from before it was sent.
            if (lease is not null && preview.TaskIdAt is DateTime at && Utc(lease.AcquiredAt) < Utc(at)
                && CardProject(preview.TaskId) is int still && (TextCard(preview) ?? preview.TaskId) == preview.TaskId) return still;
            var (beat, unsure) = lease is null ? BeatOn(preview, report) : (null, false);
            var slotCard = lease?.TaskId ?? beat;
            if (TextCard(preview) is not null) return CardProject(PlainCard(preview, slotCard));
            if (unsure) return null;
            // A stored card can be left from an earlier update, so without support from the text the slot's work comes first.
            return CardProject(slotCard ?? preview.TaskId) ?? AssignedProject(preview, report);
        }

        // The card a heartbeat gives for this preview's slot. The last one from before the capture tells what the output is
        // about, whatever took the slot since. A heartbeat has no start time, so one sent after the capture may already be
        // about the next lane: soon after, a stored card of another project makes it unsure, and later on it says nothing
        // about the preview. One sent before the capture loses to what is known since.
        (int? Card, bool Unsure) BeatOn(FleetWorkPreviewView preview, FleetLaneReport? report)
        {
            var captured = Utc(preview.CapturedAt);
            var here = everyBeat.Where(b => FleetSlotId.Same(b.MachineId, b.Lane, preview.MachineId, preview.LaneId)
                || report is not null && everyName.Means(report, b.MachineId, b.Lane, b.Card, b.At)).ToArray();
            // After a stop the slot's earlier card is no longer what the output is about.
            var beat = here.LastOrDefault(b => !b.IsAfter(preview)) is { Card: not null } last && captured - last.At <= FleetBoardComposer.QuietAfter ? last
                : here.FirstOrDefault(b => b.IsAfter(preview) && utcNow - b.At <= FleetBoardComposer.QuietAfter);
            if (beat?.Card is not int card) return (null, false);
            if (preview.TaskId == card) return (card, false);
            var sampled = beat.At;
            if (sampled - captured > FleetBoardComposer.QuietAfter) return (null, false);
            var otherStored = CardProject(preview.TaskId) is int stored && stored != CardProject(card);
            if (sampled < captured)
            {
                var claimedSince = NewestAssignment(assignments, a => Here(a, preview, report) && a.AssignedAt <= captured)
                    is { StartKnown: true } claim && claim.AssignedAt > sampled && claim.TaskId != card;
                return otherStored || claimedSince ? (null, false) : (card, false);
            }
            if (!beat.IsAfter(preview)) return (card, false);
            if (otherStored) return (null, true);
            // The card already assigned to the slot at the capture is what this preview is about.
            return NewestAssignment(assignments, a => Here(a, preview, report) && a.AssignedAt <= captured) is { } before
                && before.ProjectId != CardProject(card) ? (null, false) : (card, false);
        }

        bool Here(FleetSlotAssignment a, FleetWorkPreviewView preview, FleetLaneReport? report) =>
            SameMachine(a.MachineName, preview.MachineId) && StationLogic.Same(a.LaneId, preview.LaneId)
            || report is not null && everyName.Means(report, a.MachineName, a.LaneId, a.TaskId, a.AssignedAt);

        // The card assigned to the slot when the preview was taken outranks the project the PC is enabled for.
        int? AssignedProject(FleetWorkPreviewView preview, FleetLaneReport? report)
        {
            var captured = Utc(preview.CapturedAt);
            return NewestAssignment(assignments, a => Here(a, preview, report) && a.AssignedAt <= captured)?.ProjectId
                ?? MachineProject(preview.MachineId)
                // Without a claim time the assignment is dated by the card's last edit, so it may be older than it looks.
                ?? NewestAssignment(assignments, a => Here(a, preview, report) && !a.StartKnown
                    && a.AssignedAt - captured <= FleetBoardComposer.QuietAfter)?.ProjectId;
        }

        // A card named in the text says what the text is about, even when the slot now works on something else.
        // Only a card sent with it, or a stored card that the slot's current work confirms, outranks it.
        int? PlainCard(FleetWorkPreviewView preview, int? slotCard) =>
            TextCard(preview) is not int text || preview.TaskIdSent && preview.TaskId is not null
                || preview.TaskId is int stored && stored == slotCard ? preview.TaskId : text;

        int? TextCard(FleetWorkPreviewView preview) => preview.CardCleared ? null :
            FleetBoardComposer.CardInText(preview, id => CardProject(id) is not null);

        // True when the slot was given to different work after this preview was captured.
        bool StartedLater(Entry entry, bool moved)
        {
            var (preview, report) = (entry.Preview, entry.Report);
            var captured = Utc(preview.CapturedAt);
            var late = utcNow - captured > FleetBoardComposer.QuietAfter;
            bool OnSlot(string machineId, string laneId, int? card, DateTime at) =>
                SameMachine(machineId, preview.MachineId) && StationLogic.Same(laneId, preview.LaneId)
                || report is not null && !moved && settledNames.Means(report, machineId, laneId, card, at);

            var held = NewestLease(leases, l => OnSlot(l.MachineId, l.LaneId, l.TaskId, Utc(l.AcquiredAt)) && Utc(l.ExpiresAt) > utcNow);
            if (held is { } lease)
            {
                var card = report is null ? PlainCard(preview, lease.TaskId) : report.TaskId;
                // Renewing keeps the acquisition time, so a later one is a new run even on the same card and engine. A lease
                // from before the capture says nothing new, however late the report has become since.
                if (Utc(lease.AcquiredAt) > captured) return true;
                // So is claiming the card again while its lease goes on.
                if (assignments.Any(a => a.StartKnown && a.TaskId == lease.TaskId && a.AssignedAt > captured && OnSlot(a.MachineName, a.LaneId, a.TaskId, a.AssignedAt))) return true;
                var otherWork = report is null ? card is not null && lease.TaskId != card : Contradicts(report, lease);
                // One board would draw the leased card with the text that was sent for another.
                if (report is null && otherWork && CardProject(card) == CardProject(lease.TaskId)) return true;
            }
            // A card claimed since then starts a new run too. Without a claim time it may only have been edited.
            // Output from before the claim shows the previous run, whatever its format.
            else if (NewestAssignment(assignments, a => !a.FromHeartbeat && OnSlot(a.MachineName, a.LaneId, a.TaskId, a.AssignedAt))
                is { StartKnown: true } claim && claim.AssignedAt > captured) return true;

            // The boards draw the lane with a newer heartbeat's card, so output from before that run goes.
            // Text that only mentions a card of another project does not say whose run it was, and stays with that card.
            if (report is null) return held is null && NewRun(preview, null, settledNames) is { } run
                && !(preview.TaskId is null && TextCard(preview) is int text && CardProject(text) != CardProject(run.Card))
                && !(NewestAssignment(assignments, a => OnSlot(a.MachineName, a.LaneId, a.TaskId, a.AssignedAt)) is { StartKnown: true } next
                    && next.TaskId != run.Card && next.AssignedAt > run.At);

            // A heartbeat that names no lane, or a lease holder's, only replaces a report that already went quiet or moved away.
            if ((late || moved) && NewRun(preview, report, settledNames) is not null) return true;
            return (late || moved) && machines.Any(m => !m.IsVm
                && BeatCard(m, id => CardProject(id)) is int beat && beat != report.TaskId
                && m.SampleAt is DateTimeOffset at && FleetSlotArrival.IsAfter(at.UtcDateTime, SampleArrival(m), captured, preview.Arrival)
                && utcNow - at.UtcDateTime <= FleetBoardComposer.QuietAfter
                && m.WorktreeBranch is string lane && OnSlot(m.Name, lane, beat, at.UtcDateTime));
        }

        // Once a report is late, a newer inventory entry for its lane knows the current pull request better. Output that
        // names none takes it at any time. PcSlots has dropped the entries that are older than the lane's card.
        // A lane that gives a number alone can still take the address of that pull request from the entry of its own slot.
        FleetLaneReport WithInventory(FleetLaneReport report)
        {
            var unnamed = report is { IsPlain: true, PullNumber: null };
            var numberOnly = report is { PullNumber: not null, PullUrls.Count: 0 };
            if (IsFresh(report, utcNow) && !unnamed && !numberOnly) return report;
            var machine = observed.FirstOrDefault(m => !m.IsVm && SameMachine(m.Key, report.MachineId));
            if (machine is null) return report;
            var newer = !IsFresh(report, utcNow) && !(machine.InventoryAt?.UtcDateTime <= report.CapturedAt);
            if (!unnamed && !numberOnly && !newer) return report;
            var lane = machine.Lanes.FirstOrDefault(l => StationLogic.Same(l.Name, report.SlotId))
                ?? machine.Lanes.FirstOrDefault(l => StationLogic.Same(l.Name, report.LaneName)
                    && ReferenceEquals(report, statedNames.InInventory(machine, l.Name,
                        BeatCard(machine, id => CardProject(id)), leases, out _)));
            if (lane?.Reference is not string reference || !FleetBoardComposer.LaneIsRunning(lane.State)
                || PullIn([reference], report.PullNumber) is not (int number, var found)) return report;
            var urls = found;
            var sameNumber = number == report.PullNumber;
            // Numbers repeat across repositories, so the same number at another address is other work.
            if (sameNumber && (urls.Length == 0 || urls.Contains(report.PullUrl, StringComparer.OrdinalIgnoreCase))) return report;
            if (!unnamed && !newer && !sameNumber) return report;
            return report with
            {
                PullNumber = number, PullUrl = urls is [var address] ? address : null, PullUrls = urls,
                Branch = sameNumber && report.PullUrls.Count == 0 ? report.Branch : null
            };
        }
    }

    /// <summary>A live claim on the slot fills in a card or engine the report does not give.</summary>
    private static FleetLaneReport WithLease(
        FleetLaneReport report, IReadOnlyList<FleetTaskLeaseView> leases, LaneNames names, DateTime utcNow)
    {
        // The lease is older than this capture, so it cannot undo what the sender said with it.
        if (report is { TaskId: not null, Engine: not null }) return report;
        var lease = LeaseBehind(report, leases, names, utcNow);
        if (!FleetBoardComposer.IsActiveLease(lease, utcNow)) return report;
        return report with
        {
            TaskId = report.CardCleared ? null : lease!.TaskId,
            Engine = report.Engine ?? (string.IsNullOrWhiteSpace(lease!.Provider) ? null : lease.Provider)
        };
    }

    /// <summary>
    /// The lease this report was made under, if any. Its own slot counts before its lane name, and the name counts
    /// only when it means this slot and no other.
    /// </summary>
    private static FleetTaskLeaseView? LeaseBehind(
        FleetLaneReport report, IReadOnlyList<FleetTaskLeaseView> leases, LaneNames names, DateTime utcNow)
    {
        // The lease of a lane that says it has no card still tells its project and engine.
        bool Fits(FleetTaskLeaseView lease) => Utc(lease.ExpiresAt) > utcNow
            && Utc(lease.AcquiredAt) <= report.CapturedAt && !Contradicts(report with { CardCleared = false }, lease);
        return NewestLease(leases, l => InSlot(report, l.MachineId, l.LaneId) && Fits(l))
            ?? NewestLease(leases, l => names.Means(report, l) && Fits(l));
    }

    /// <summary>
    /// True when a report and a lease cannot be the same work. A report without a card is compared by the project and
    /// engine it states. GSD is a lease provider but not an engine, so it contradicts none.
    /// </summary>
    private static bool Contradicts(FleetLaneReport report, FleetTaskLeaseView lease)
    {
        if (report.TaskId is int card) return card != lease.TaskId;
        if (report.CardCleared) return true;
        return report.ProjectId is int project && project != lease.ProjectId
            || report.Engine is string engine && !string.IsNullOrWhiteSpace(lease.Provider)
                && !StationLogic.Same(lease.Provider, "GSD") && !StationLogic.Same(engine, lease.Provider);
    }

    private static FleetTaskLeaseView? NewestLease(
        IEnumerable<FleetTaskLeaseView> leases, Func<FleetTaskLeaseView, bool> match) =>
        leases.Where(match).OrderByDescending(l => l.AcquiredAt).ThenByDescending(l => l.TaskId).FirstOrDefault();

    internal static bool InWindow(DateTime capturedAt, DateTime utcNow) =>
        utcNow - Utc(capturedAt) <= KeepFor && utcNow - Utc(capturedAt) >= -ClockSkew;

    public static bool IsFresh(FleetLaneReport report, DateTime utcNow) =>
        utcNow - report.CapturedAt <= FleetBoardComposer.QuietAfter;

    /// <summary>Finds a lane by slot, or by the name it reports, which is what PC inventories list.</summary>
    public FleetLaneReport? Find(string? machineId, string? laneId) =>
        machineId is null || laneId is null ? null
        : Matching(Current, occupiedSlots, machineId, laneId) is { Length: > 1 } several
            ? several.FirstOrDefault(r => namedSlots.TryGetValue(SlotKey(machineId, laneId), out var slot) && StationLogic.Same(r.SlotId, slot))
        : Matching(Current, occupiedSlots, machineId, laneId).FirstOrDefault();

    /// <summary>True when several of the lanes here report this name and nothing tells which is meant. It is one of them, not one more.</summary>
    public bool IsAmbiguous(string machineId, string laneId) =>
        Matching(Current, occupiedSlots, machineId, laneId).Length > 1 && Find(machineId, laneId) is null;

    /// <summary>The slot that counts as the one on this card when several share a name.</summary>
    internal string? SharedNameSlot(string machineId, string laneId, int taskId) => Matching(Current, occupiedSlots, machineId, laneId)
        .Where(r => r.TaskId == taskId).OrderBy(r => r.SlotId, StringComparer.OrdinalIgnoreCase).Select(r => SlotOf(r.MachineId, r.SlotId)).FirstOrDefault();

    /// <summary>The machine and slot a card was claimed for, or null when the claim is old or does not tell which machine it means.</summary>
    internal FleetSlotAssignment? ClaimOf(int taskId) => claims.FirstOrDefault(c => c.TaskId == taskId && !c.FromHeartbeat);

    /// <summary>The slot a card was claimed for, which the claim may give by lane name.</summary>
    internal string ClaimedSlot(TaskItem task) => ClaimOf(task.Id)?.LaneId ?? FleetBoardComposer.LaneFrom(task);

    /// <summary>This project's cards for one slot, from claims and from heartbeats that a sibling lane has since overwritten, newest first.</summary>
    internal IEnumerable<FleetSlotAssignment> ClaimsOn(string machineId, string laneId) => claims
        .Where(c => FleetSlotId.Same(c.MachineName, c.LaneId, machineId, laneId))
        .OrderByDescending(c => c.AssignedAt).ThenByDescending(c => c.TaskId);

    /// <summary>This project's lanes that only a sibling-overwritten heartbeat shows.</summary>
    internal IReadOnlyList<FleetSlotAssignment> BeatLanes(TeamMachine machine) => beatLanes.GetValueOrDefault(machine.Name) ?? [];

    /// <summary>This project's assigned processes beside lanes that report.</summary>
    internal IReadOnlyList<(string Engine, string Lane)> AssignedProcesses(TeamMachine machine) => assignedProcesses.GetValueOrDefault(machine.Name) ?? [];

    public IEnumerable<FleetLaneReport> For(TeamMachine machine) =>
        Current.Where(r => SameMachine(r.MachineId, machine.Key));

    /// <summary>True when lanes of any project report from this PC, so process counts are not turned into lanes.</summary>
    public bool Reports(TeamMachine machine) =>
        Current.Concat(elsewhere).Any(r => SameMachine(r.MachineId, machine.Key));

    /// <summary>Known runs on this PC that belong to other projects, with their engine where it is known. Process counts include them.</summary>
    internal IReadOnlyList<(string Slot, string? Engine)> WorkersElsewhere(TeamMachine machine) => workElsewhere.GetValueOrDefault(machine.Name) ?? [];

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
        machine.CurrentCardId is null || !Reports(machine) ? null
        : machine.HeartbeatSlot ?? (string.IsNullOrWhiteSpace(machine.WorktreeBranch) ? null : machine.WorktreeBranch);

    /// <summary>
    /// The lane named by a PC heartbeat that is on the same card as a lease from a different slot. The lease does not
    /// say its branch, so only a name that is certainly a slot counts, and only a sample taken during both runs.
    /// </summary>
    public static string? HeartbeatBesideLease(TeamMachine machine, IReadOnlyList<FleetTaskLeaseView> leases, DateTime utcNow)
    {
        var name = machine.LaneSent ?? machine.WorktreeBranch;
        if (string.IsNullOrWhiteSpace(name) || machine.CurrentCardId is not int card || machine.SampleAt is not DateTimeOffset at
            || utcNow - at.UtcDateTime > FleetBoardComposer.QuietAfter
            || machine.LaneSent is null && !SlotName().IsMatch(name) && !machine.Lanes.Any(l => StationLogic.Same(l.Name, name))) return null;
        var local = leases.Where(l => SameMachine(l.MachineId, machine.Name)).ToArray();
        return !local.Any(l => StationLogic.Same(l.LaneId, name))
            && local.Any(l => l.TaskId == card && FleetBoardComposer.IsActiveLease(l, utcNow) && Utc(l.AcquiredAt) <= at.UtcDateTime)
            ? name : null;
    }

    private bool Replaced(string machineId, string slotId) => replacedSlots.Contains(SlotKey(machineId, slotId));

    /// <summary>One key per physical lane, however the machine and lane were named.</summary>
    public string SlotOf(string machineId, string laneId) => SlotKey(machineId, SlotIdOf(machineId, laneId));

    public string SlotIdOf(string machineId, string laneId) => Find(machineId, laneId)?.SlotId
        ?? namedSlots.GetValueOrDefault(SlotKey(machineId, laneId)) ?? laneId;

    public static FleetLaneReport? Parse(FleetWorkPreviewView preview)
    {
        var (summary, header, rejected) = FirstLines(preview, null);
        // A rejected first line says nothing about this work but the lane's name, and only when no summary gives it.
        var report = !rejected ? header is null ? summary : header with { ProjectId = header.ProjectId ?? summary?.ProjectId }
            : summary ?? new(preview.MachineId, preview.LaneId, header!.LaneName, null, null, null, null, null, null, header.CapturedAt, HasHeader: false);
        if (rejected) preview = preview with { FirstLineRejected = true };
        if (report is null)
            return preview.LaneName is string known && !StationLogic.Same(known, preview.LaneId) ? PlainReport(preview, known) : null;
        // A card kept from an earlier update counts when it is known when it was sent. Otherwise it can be the previous lane's.
        var card = preview.TaskIdSent ? preview.TaskId ?? report.TaskId
            : report.TaskId ?? (report.HasHeader || preview.TaskIdAt is null ? null : preview.TaskId);
        var urls = OwnPullUrls(preview, report.PullNumber);
        return report with
        {
            PullUrl = urls is [var url] ? url : null,
            PullUrls = urls,
            TaskId = card,
            ProjectId = report.ProjectId ?? (card is null ? preview.RunProjectId : null),
            // A full first line without a card says as much as a card that was cleared by id.
            CardCleared = card is null && (preview.CardCleared || report.HasHeader),
            NamedSince = NamedSince(preview, report.LaneName),
            Arrival = preview.Arrival
        };
    }

    /// <summary>
    /// The preview, marked when its first line is about other work. Everything that reads the text of a preview goes by this
    /// mark, so a rejected line gives no card, project, engine, pull request or address anywhere.
    /// </summary>
    internal static FleetWorkPreviewView Accepted(FleetWorkPreviewView preview, Func<int, int?> cardProject) =>
        preview.FirstLineRejected || !FirstLines(preview, cardProject).Rejected ? preview : preview with { FirstLineRejected = true };

    /// <summary>What the summary and the first terminal line say, and whether that line is about other work.</summary>
    private static (FleetLaneReport? Summary, FleetLaneReport? Header, bool Rejected) FirstLines(FleetWorkPreviewView preview, Func<int, int?>? cardProject)
    {
        var captured = Utc(preview.CapturedAt);
        // A long tail can be cut from the front, which loses the header. The summary still names the lane and PR.
        var match = SummaryLine().Match(preview.SummaryText?.Trim() ?? "");
        var summary = match.Success && (match.Groups["project"].Success || match.Groups["pull"].Success)
            ? new FleetLaneReport(preview.MachineId, preview.LaneId, match.Groups["lane"].Value, null,
                Number(match.Groups["pull"].Value), null, null, null, null, captured,
                Number(match.Groups["project"].Value), HasHeader: false)
            : null;
        if (ParseHeader(preview, captured) is not { } header) return (summary, null, false);
        // A card sent as an id, or its absence, is what the sender means. A first line about another card or about none is
        // left over from earlier work, and so is one that names another project than the summary or the sent card has. One of
        // another lane than the summary is what this lane printed itself, left first by a cut tail.
        var rejected = preview.FirstLineRejected
            || preview.TaskIdSent && header.TaskId != preview.TaskId
            || header.ProjectId is int stated && (summary?.ProjectId is int current && current != stated
                || preview is { TaskIdSent: true, TaskId: int sent } && cardProject?.Invoke(sent) is int owner && owner != stated)
            || summary is not null && !StationLogic.Same(summary.LaneName, header.LaneName);
        return (summary, header, rejected);
    }

    /// <summary>Output without a header or summary, from a lane whose name is known from before.</summary>
    private static FleetLaneReport PlainReport(FleetWorkPreviewView preview, string laneName)
    {
        var (pull, _) = PullIn([preview.SummaryText, preview.OwnTail, preview.DiffSummary]);
        var urls = OwnPullUrls(preview, pull);
        return new(preview.MachineId, preview.LaneId, laneName, null, pull, null,
            preview.TaskIdSent || preview.TaskIdAt is not null ? preview.TaskId : null, null, null, Utc(preview.CapturedAt), HasHeader: false, PullUrl: urls is [var url] ? url : null)
        {
            IsPlain = true, PullUrls = urls, CardCleared = preview.CardCleared, ProjectId = preview.TaskId is null ? preview.RunProjectId : null, NamedSince = NamedSince(preview, laneName),
            Arrival = preview.Arrival
        };
    }

    private static DateTime? NamedSince(FleetWorkPreviewView preview, string laneName) =>
        StationLogic.Same(preview.LaneName, laneName) && preview.LaneNameSince is DateTime since ? Utc(since) : null;

    /// <summary>The addresses of this pull request in the lane's own output. Numbers repeat, so there can be several.</summary>
    private static string[] OwnPullUrls(FleetWorkPreviewView preview, int? pull) =>
        PullUrlsIn([preview.SummaryText, preview.OwnTail, preview.DiffSummary], pull);

    internal static string[] PullUrlsIn(IEnumerable<string?> texts, int? pull) => pull is not int number ? [] :
        [.. texts.SelectMany(text => PullAddress().Matches(text ?? "").Select(m => m.Value))
            .Where(url => MirroredDescription.ItemNumberForUrl(url, "pull") == number.ToString())
            .Select(PullAddressOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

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
                return captured - DateTime.MinValue > TimeSpan.FromMinutes(minutes) ? captured.AddMinutes(-minutes) : null;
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

    private static bool SameMachine(string a, string b) => FleetSlotId.SameMachine(a, b);

    private static string SlotKey(string machineId, string slotId) => MachineName(machineId) + "/" + slotId;

    /// <summary>The key of a machine: the bare name of a PC, or the typed id of a VM, which can have the same name.</summary>
    private static string MachineName(string machineId) => FleetSlotId.IsVm(machineId) ? machineId : FleetSlotId.Name(machineId);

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
