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

    /// <summary>When the slot first reported under this name, when the store knows.</summary>
    public DateTime? NamedSince { get; init; }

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
    private readonly Dictionary<string, int> workElsewhere = new(StringComparer.OrdinalIgnoreCase);
    // The slot behind a lane name that the current reports alone do not give, by PC and name.
    private readonly Dictionary<string, string> namedSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FleetSlotAssignment> claims = [];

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
            .Concat(input.Tasks.Select(t => FleetSlotAssignment.From(t, projectId, input.UtcNow)).OfType<FleetSlotAssignment>()
                // The card's text may leave out the machine kind, which the loaded assignment knows.
                .Select(own => input.SlotAssignments.FirstOrDefault(a => a.TaskId == own.TaskId && StationLogic.Same(a.LaneId, own.LaneId)
                    && StationLogic.Same(FleetSlotId.Name(a.MachineName), FleetSlotId.Name(own.MachineName))) is { } known
                    ? own with { MachineName = known.MachineName } : own)).ToArray();
        var settled = Settle(input.Previews, input.Leases, input.Machines, CardProject, input.MachineProjects, assignments, input.UtcNow);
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

            // Lanes without an inventory entry: the composer would draw these from a preview or the process count.
            var candidates = settled.Previews.Select(p => p.Preview)
                .Where(p => SameMachine(p.MachineId, machine.Name)
                    && FleetBoardComposer.PreviewLaneIsCurrent(machine, p, input.UtcNow)).Select(p => p.LaneId)
                .Concat(FleetBoardComposer.ProcessLanes(machine).Select(l => l.Lane))
                .Where(lane => !machine.Lanes.Any(l => StationLogic.Same(l.Name, lane))).ToArray();
            var drawn = candidates.Where(lane => IsMine(lane) != true).ToArray();
            var hasOwnLane = drawn.Length < candidates.Length || lanes.Any(l => FleetBoardComposer.LaneIsRunning(l.State))
                || mine.Any(r => SameMachine(r.MachineId, machine.Key)) || leases.Any(l => SameMachine(l.MachineId, machine.Name));
            // A card named only in the text of a heartbeat for no particular lane is shown on one of this project's lanes.
            if (pc.CardIsFromText && pc.BeatLane is null && hasOwnLane) machine = machine with { CurrentCardId = null };

            var working = settled.Leases.Except(leases).Where(l => SameMachine(l.MachineId, machine.Name)).Select(l => l.LaneId)
                .Concat(set.elsewhere.Where(r => SameMachine(r.MachineId, machine.Key)).Select(r => r.SlotId))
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
            set.workElsewhere[machine.Name] = foreignPc
                ? Math.Max(working.Count, (machine.ClaudeRuns ?? 0) + (machine.CodexRuns ?? 0))
                : working.Count;

            var local = all.Where(r => SameMachine(r.MachineId, machine.Key)).ToArray();
            // A heartbeat without a known card belongs to its lane. If it names none, it may describe any lane left out
            // above, so something else must show that it is this project's. A card id that does not exist shows nothing.
            var foreignLane = pc.BeatProject is null && (pc.BeatLane is null
                ? working.Count > 0 || !onlyThisProject && (machine.CurrentCardId is not null || !hasOwnLane)
                : IsMine(pc.BeatLane) != true);
            var keepsHeartbeat = !foreignBeat && !foreignLane && (local.Length == 0
                || NamesAnotherLane(machine, local) && !set.Replaced(machine.Name, machine.WorktreeBranch!));
            if (!keepsHeartbeat) return machine with { Lanes = lanes, CurrentCardId = null, WorktreeBranch = null, EngineStatus = null };
            var foreignText = FleetBoardComposer.ParseCardNumber(machine.EngineStatus) is int named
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
            Machine = Machine with { Lanes = [.. Machine.Lanes.Select(l => l.Reference is not null && ReferenceIsOld(l.Name) ? l with { Reference = null } : l)] };

            if (LostToOtherWork()) Machine = Machine with { CurrentCardId = null, WorktreeBranch = null, EngineStatus = null };
            // The slot still runs, so its name stays.
            else if (LostToNewerPreview()) Machine = Machine with { CurrentCardId = null, EngineStatus = null };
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

        /// <summary>
        /// True when the slot got its present card after the inventory was taken, so the inventory shows the previous run.
        /// A heartbeat from the same sample that already had the card shows otherwise, but only for the slot it is about.
        /// </summary>
        private bool ReferenceIsOld(string lane)
        {
            if (Machine.InventoryAt?.UtcDateTime is not DateTime taken) return false;
            var slot = SlotFor(lane);
            bool Here(string machineId, string laneId) => SameMachine(machineId, Machine.Key) && (StationLogic.Same(laneId, slot) || StationLogic.Same(laneId, lane));
            var onSlot = settled.Previews.Where(p => Here(p.Preview.MachineId, p.Preview.LaneId)).Select(p => p.Preview).ToArray();
            var evidence = settled.AllLeases.Where(l => Here(l.MachineId, settled.Names.SlotOf(l)))
                .Select(l => new FleetSlotEvidence(Utc(l.AcquiredAt), FleetSlotSource.Lease, l.TaskId))
                .Concat(assignments.Where(a => (a.StartKnown || a.FromHeartbeat) && Here(a.MachineName, a.LaneId))
                    .Select(a => new FleetSlotEvidence(a.AssignedAt, a.FromHeartbeat ? FleetSlotSource.Heartbeat : FleetSlotSource.Claim, a.TaskId)))
                .Concat(settled.Sent.Where(p => Here(p.MachineId, p.LaneId) && (p.TaskId is not null || p.CardCleared))
                    .Select(p => new FleetSlotEvidence(Utc(p.TaskIdAt ?? p.CapturedAt), FleetSlotSource.Sent, p.TaskId)))
                .ToList();
            var beatHere = observedCard is not null && StationLogic.Same(observedSlot, slot);
            if (beatHere && Machine.SampleAt is DateTimeOffset beatAt)
                evidence.Add(new(beatAt.UtcDateTime, FleetSlotSource.Heartbeat, observedCard));

            var holder = HolderOf(lane);
            if (holder is not null && Utc(holder.AcquiredAt) > taken) return true;
            if (onSlot.Any(p => p.CardSince is DateTime since && Utc(since) > taken)) return true;
            var card = holder?.TaskId ?? evidence.MaxBy(e => e.At)?.TaskId;
            if (FleetSlotCard.Started(evidence, card, DateTime.MaxValue) > taken) return true;
            return holder is null && AssignedTo(lane) is { StartKnown: true } claim && claim.AssignedAt > taken
                && !(beatHere && claim.TaskId == observedCard && Machine.InventoryAt >= Machine.SampleAt);
        }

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
                && InWindow(p.Preview.CapturedAt, utcNow) && Utc(p.Preview.CapturedAt) > Machine.SampleAt?.UtcDateTime);

        private bool ShowsOtherWork(FleetWorkPreviewView preview, int? project, int card)
        {
            var text = FleetBoardComposer.CardInText(preview) is int named && cardProject(named) is not null ? named : (int?)null;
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
        public FleetLaneReport? Find(string machineId, string laneId, int? card)
        {
            var found = Candidates(machineId, laneId);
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
            var newest = Newest(found, r => r);
            return found.Any(r => !ReferenceEquals(r, newest) && apart(r, newest)) ? null : newest;
        }

        public bool Means(FleetLaneReport report, string machineId, string laneId, int? card) =>
            InSlot(report, machineId, laneId) || Find(machineId, laneId, card) is { } found && InSlot(report, found.MachineId, found.SlotId);

        public bool Means(FleetLaneReport report, FleetTaskLeaseView lease) => Means(report, lease.MachineId, lease.LaneId, lease.TaskId);

        public string SlotOf(FleetTaskLeaseView lease) => SlotOf(lease.MachineId, lease.LaneId, lease.TaskId);

        /// <summary>
        /// The slot a name means, also when the work under that name replaced the report that gave it. The name itself
        /// when nothing tells.
        /// </summary>
        public string SlotOf(string machineId, string laneId, int? card) =>
            (before?.Find(machineId, laneId, card) ?? Find(machineId, laneId, card))?.SlotId ?? laneId;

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

    /// <summary>
    /// For the store: tells whether a name in dated evidence about a card means the slot of the first of these reports. It
    /// follows the rules of the boards.
    /// </summary>
    internal static bool NameMeansFirst(
        IReadOnlyList<FleetLaneReport> reports, IReadOnlyList<FleetTaskLeaseView> leases, IReadOnlyDictionary<int, int> cardProjects,
        string name, int? card, DateTime utcNow) =>
        new LaneNames(reports, reports.Select(r => SlotKey(r.MachineId, r.SlotId)).ToHashSet(StringComparer.OrdinalIgnoreCase), leases, [],
            id => id is int known && cardProjects.TryGetValue(known, out var project) ? project : null, utcNow, apart: (a, b) => !SameRun(a, b))
            .Means(reports[0], reports[0].MachineId, name, card);

    /// <summary>The lane name in a preview's text, and the card in its first line.</summary>
    internal static (string? LaneName, bool HeaderSent, int? TaskId) StatedBy(string? summary, string? terminal)
    {
        var report = Parse(new(0, "", "", null, "text", summary, terminal, null, null, false, default, ""));
        return (report?.LaneName, report?.HasHeader == true, report?.TaskId);
    }

    /// <summary>Two slots that report one lane name have the same lane only if the card or pull request is the same too.</summary>
    private static bool SameRun(FleetLaneReport a, FleetLaneReport b) =>
        a.TaskId is not null && a.TaskId == b.TaskId || a.PullNumber is not null && a.PullNumber == b.PullNumber;

    /// <summary>The newest report. The slot id settles a tie, so the order of the previews never matters.</summary>
    private static T Newest<T>(IEnumerable<T> items, Func<T, FleetLaneReport> report) =>
        items.OrderByDescending(i => report(i).CapturedAt).ThenBy(i => report(i).SlotId, StringComparer.OrdinalIgnoreCase).First();

    /// <summary>The card of a PC heartbeat, when it exists. Its status text counts when no existing card id was sent.</summary>
    private static int? BeatCard(TeamMachine machine, Func<int, int?> cardProject) =>
        machine.CurrentCardId is int sent && cardProject(sent) is not null ? sent
        : FleetBoardComposer.ParseCardNumber(machine.EngineStatus) is int named && cardProject(named) is not null ? named : null;

    /// <summary>The lane a PC heartbeat describes: the one it names, else the only one running, else the only process.</summary>
    internal static string? BeatLane(TeamMachine machine)
    {
        var name = machine.WorktreeBranch;
        if (!string.IsNullOrWhiteSpace(name)
            && (!name.Contains('/') || machine.Lanes.Any(l => StationLogic.Same(l.Name, name)))) return name;
        var running = machine.Lanes.Where(l => FleetBoardComposer.LaneIsRunning(l.State)).Select(l => l.Name).ToArray();
        if (running.Length == 0) running = FleetBoardComposer.ProcessLanes(machine).Select(l => l.Lane).ToArray();
        return running.Length == 1 ? running[0] : null;
    }

    /// <summary>Every card a PC heartbeat names, so the caller can look up their projects.</summary>
    public static IEnumerable<int> HeartbeatCards(IEnumerable<TeamMachine> machines) =>
        machines.SelectMany(m => m.SlotBeats.Select(b => (int?)b.CardId)
            .Append(m.CurrentCardId).Append(FleetBoardComposer.ParseCardNumber(m.EngineStatus))).OfType<int>();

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

    /// <summary>
    /// Every current lane with its project, for views that cover the whole fleet. It also lists observed work that sends
    /// no report, under the project that the boards give it, or under none. A bare process count names no lane.
    /// </summary>
    public static IReadOnlyList<FleetPlacedLane> Place(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow,
        IReadOnlyList<TeamMachine>? machines = null, IReadOnlyList<FleetSlotAssignment>? assignments = null)
    {
        int? CardProject(int id) => cardProjects.TryGetValue(id, out var owner) ? owner
            : leases.FirstOrDefault(l => l.TaskId == id)?.ProjectId;
        var settled = Settle(previews, leases, machines ?? [], CardProject, machineProjects, assignments ?? [], utcNow);
        var observed = new Dictionary<string, FleetPlacedLane>(StringComparer.OrdinalIgnoreCase);

        // One row per slot. The first source to give a field wins, and a source about another card adds nothing.
        var cleared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string machineId, string lane, int? project, DateTime at, int? card, string? engine, params string?[] texts)
        {
            if (cleared.Contains(SlotKey(machineId, lane))) card = null;
            string? url = null;
            var pull = texts.Select(t => t is not null && FleetBoardComposer.TryPull(t, out var number, out url) ? number : (int?)null)
                .FirstOrDefault(n => n is not null);
            var key = SlotKey(machineId, lane);
            if (!observed.TryGetValue(key, out var known))
            {
                observed[key] = new(new(machineId, lane, lane, engine, pull, null, card, null, null, at, HasHeader: false, PullUrl: pull is null ? null : url)
                    { CardCleared = cleared.Contains(key) }, project);
                return;
            }
            var report = known.Report;
            if (report.TaskId is int shown && card is int other && shown != other) return;
            observed[key] = known with
            {
                Report = report with
                {
                    TaskId = report.TaskId ?? card, Engine = report.Engine ?? engine,
                    PullNumber = report.PullNumber ?? pull,
                    PullUrl = report.PullUrl ?? (pull is not null && (report.PullNumber ?? pull) == pull ? url : null)
                }
            };
        }

        var pcs = (machines ?? []).Where(m => !m.IsVm && StationLogic.Ready(m))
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
            if (beatFresh && pc.BeatLane is string about && pc.BeatProject is not null)
                AddHere(about, at, machine.CurrentCardId, null);

            // Text that belongs to another project's card says nothing about the lane's present work.
            var plain = settled.Previews.Where(p => SameMachine(p.Preview.MachineId, machine.Name) && InWindow(p.Preview.CapturedAt, utcNow)
                && IsPlain(settled, p.Preview) && p.ProjectId == pc.Owner(p.Preview.LaneId, out _)).Select(p => p.Preview).ToArray();
            void AddPreview(FleetWorkPreviewView preview)
            {
                // A late preview of a slot that nothing else shows is a finished lane here, as on the boards.
                if (FleetBoardComposer.PreviewLaneIsCurrent(machine, preview, utcNow)) AddHere(preview.LaneId, Utc(preview.CapturedAt),
                    preview.TaskId is int stored && CardProject(stored) is not null ? stored : null, null,
                    preview.SummaryText, preview.TerminalTail, preview.DiffSummary);
            }
            // The boards read a late preview after the inventory.
            foreach (var preview in plain.Where(p => utcNow - Utc(p.CapturedAt) <= FleetBoardComposer.QuietAfter)) AddPreview(preview);
            foreach (var lane in machine.Lanes.Where(l => FleetBoardComposer.LaneIsRunning(l.State)))
                AddHere(lane.Name, at, null, null, lane.Reference);
            foreach (var preview in plain) AddPreview(preview);
            foreach (var lane in machine.Lanes.Where(l => FleetBoardComposer.LaneIsRunning(l.State)))
                if (pc.AssignedTo(lane.Name) is { } claim && claim.ProjectId == pc.Owner(lane.Name, out _))
                    AddHere(lane.Name, at, claim.TaskId, null);

            // A process count names no lane, but a card can have been assigned to the slot that it stands for.
            var local = settled.Lanes.Select(l => l.Report).Where(r => SameMachine(r.MachineId, machine.Key)).ToArray();
            if (local.Length == 0)
                foreach (var (engine, lane) in FleetBoardComposer.ProcessLanes(machine).Skip(observed.Values.Count(l => SameMachine(l.Report.MachineId, machine.Key))))
                    if (pc.AssignedTo(lane) is { } claim && claim.ProjectId == pc.Owner(lane, out _))
                        AddHere(lane, at, claim.TaskId, engine);

            if (!beatFresh) continue;
            if (local.Length > 0 && !NamesAnotherLane(machine, local) || pc.BeatLane is string named && Listed(named)) continue;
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
                preview.SummaryText, preview.TerminalTail, preview.DiffSummary);
        return [.. settled.Lanes, .. observed.Values];
    }

    /// <summary>The previews that may be shown on one project's board.</summary>
    public static IReadOnlyList<FleetWorkPreviewView> PreviewsFor(
        int projectId, IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyDictionary<int, int> cardProjects, IReadOnlyDictionary<string, int> machineProjects, DateTime utcNow,
        IReadOnlyList<TeamMachine>? machines = null, IReadOnlyList<FleetSlotAssignment>? assignments = null) =>
        Settle(previews, leases, machines ?? [], id => cardProjects.TryGetValue(id, out var owner) ? owner : null,
            machineProjects, assignments ?? [], utcNow)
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
        IReadOnlyList<FleetWorkPreviewView> Sent);

    /// <summary>One stored preview, what it reports, and the lane it is: PC, resolved project and lane name.</summary>
    private sealed record Entry(FleetWorkPreviewView Preview, FleetLaneReport? Report, int? ProjectId, string LaneKey)
    {
        /// <summary>True when a newer heartbeat gave the slot another card, so only the lane is left of the preview.</summary>
        public bool OutputIsOld { get; init; }
    }

    /// <summary>One lane's heartbeat with a card that exists. <c>Current</c> is the PC's newest, which the boards draw by themselves.</summary>
    private sealed record Beat(string MachineId, string Lane, int Card, DateTime At, bool Current);

    private static Settled Settle(
        IReadOnlyList<FleetWorkPreviewView> previews, IReadOnlyList<FleetTaskLeaseView> leases,
        IReadOnlyList<TeamMachine> machines, Func<int, int?> cardProject,
        IReadOnlyDictionary<string, int> machineProjects, IReadOnlyList<FleetSlotAssignment> assignments, DateTime utcNow)
    {
        // A preview dated in the future comes from a wrong clock. It replaces nothing and says nothing about current work.
        // The card that newer evidence had given the slot at the capture counts like a retained one.
        previews = previews.Where(p => Utc(p.CapturedAt) - utcNow <= ClockSkew)
            .Select(p => p.TaskId is null && p.HolderId is not null ? p with { TaskId = p.HolderId, TaskIdAt = p.HolderAt, TaskIdSent = false } : p).ToArray();
        int? CardProject(int? card) => card is int id
            ? cardProject(id) ?? leases.FirstOrDefault(l => l.TaskId == id)?.ProjectId : null;
        int? MachineProject(string machineId) =>
            machineProjects.TryGetValue(MachineName(machineId), out var only) ? only : null;

        var beats = machines.Where(m => !m.IsVm).SelectMany(m =>
        {
            var current = m.WorktreeBranch is string lane && m.SampleAt is DateTimeOffset at && BeatCard(m, id => CardProject(id)) is int card
                ? new Beat(m.Key, lane, card, at.UtcDateTime, true) : null;
            return m.SlotBeats.Where(b => CardProject(b.CardId) is not null && !StationLogic.Same(b.LaneName, m.WorktreeBranch))
                .Select(b => new Beat(m.Key, b.LaneName, b.CardId, Utc(b.At), false)).Concat(current is null ? [] : [current]);
        }).ToArray();
        assignments = [.. Typed(assignments), .. beats.Where(b => !b.Current).Select(b =>
            new FleetSlotAssignment(b.Card, CardProject(b.Card)!.Value, b.MachineId, b.Lane, b.At) { StartKnown = false, FromHeartbeat = true })];

        LaneNames Names(IEnumerable<FleetLaneReport> of, HashSet<string> slots,
            Func<FleetLaneReport, FleetLaneReport, bool>? apart = null, LaneNames? before = null) =>
            new([.. of], slots, leases, assignments, CardProject, utcNow, apart, before);

        // A lane that changed slots leaves its last preview behind. Where the PC still ran both slots after it, they are
        // two lanes that use one name. So they are when the old slot still reported after the new one had the name. Neither one card nor one pull request makes them the same worker.
        bool Apart(FleetLaneReport older, FleetLaneReport newer) => IsFresh(older, utcNow)
            && (older.CapturedAt > newer.NamedSince || machines.Any(m => !m.IsVm && SameMachine(m.Key, older.MachineId) && m.InventoryAt?.UtcDateTime >= older.CapturedAt
                && new[] { older, newer }.All(r => m.Lanes.Any(l =>
                    StationLogic.Same(l.Name, r.SlotId) && FleetBoardComposer.LaneIsRunning(l.State)))));

        var parsed = previews.Select(p => (Preview: p, Report: Parse(p))).ToArray();
        LaneNames EveryName()
        {
            var recent = parsed.Where(p => InWindow(p.Preview.CapturedAt, utcNow)).ToArray();
            return Names(recent.Select(p => p.Report).OfType<FleetLaneReport>(),
                recent.Select(p => SlotKey(p.Preview.MachineId, p.Preview.LaneId)).ToHashSet(StringComparer.OrdinalIgnoreCase), Apart);
        }
        var everyName = EveryName();
        parsed = parsed.Select(p => Dated(p.Preview, p.Report)).ToArray();
        everyName = EveryName();

        var read = parsed.Select(item =>
        {
            var preview = item.Preview;
            if (item.Report is not { } report) return new Entry(preview, null, null, "");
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
        }).ToArray();
        // A lane can move between slots, and the old slot keeps its last preview. Only the newest one is the lane.
        var newest = read.Where(e => e.Report is not null).GroupBy(e => e.LaneKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Newest(g, e => e.Report!), StringComparer.OrdinalIgnoreCase);
        bool Moved(Entry e) => !e.OutputIsOld && e.Report is not null && !ReferenceEquals(newest[e.LaneKey], e) && !Apart(e.Report, newest[e.LaneKey].Report!);
        var occupied = read.Where(e => !Moved(e) && InWindow(e.Preview.CapturedAt, utcNow))
            .Select(e => SlotKey(e.Preview.MachineId, e.Preview.LaneId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var settledNames = Names(read.Where(e => e.Report is not null && !Moved(e)).Select(e => e.Report!), occupied);

        var kept = read.Select(e => (Entry: e, Beat: HandedOver(e, Moved(e)))).Where(e => e.Beat is not null || !StartedLater(e.Entry, Moved(e.Entry)))
            .Select(e => e.Beat is null ? e.Entry : e.Entry with
            {
                OutputIsOld = true,
                Report = new(e.Entry.Preview.MachineId, e.Entry.Preview.LaneId, e.Entry.Report?.LaneName ?? e.Entry.Preview.LaneId, null, null, null,
                    e.Beat.Card, null, null, e.Beat.At, HasHeader: false) { IsPlain = true },
                ProjectId = CardProject(e.Beat.Card)
            }).ToArray();
        // The entries as they are now, for the checks that compare with the newest one of each lane.
        read = [.. read.Select(e => kept.FirstOrDefault(k => k.OutputIsOld && ReferenceEquals(k.Preview, e.Preview)) ?? e)];
        var stated = kept.Where(e => e.Report is not null && !Moved(e) && InWindow(e.Report.CapturedAt, utcNow))
            .Select(e => new FleetPlacedLane(WithLease(e.Report!, leases, settledNames, utcNow), e.ProjectId)).ToArray();
        var statedNames = Names(stated.Select(l => l.Report), occupied);
        var current = stated;
        // Work that replaced a report may still use the name that only this report tied to the slot.
        var names = Names(current.Select(l => l.Report), occupied, before: Names(
            read.Where(e => e.Report is not null && !Moved(e) && InWindow(e.Report.CapturedAt, utcNow)).Select(e => e.Report!), occupied));

        // The slot a lane left is only blocked while that lane still reports from its new slot.
        var left = kept.Where(e => Moved(e) && InWindow(newest[e.LaneKey].Report!.CapturedAt, utcNow))
            .Select(e => (Old: e.Report!, New: newest[e.LaneKey].Report!)).ToArray();
        var held = leases.Where(lease =>
        {
            if (left.Any(m => InSlot(m.Old, lease.MachineId, lease.LaneId) && Utc(lease.AcquiredAt) <= m.New.CapturedAt)) return false;
            // What is left here is older than the report, so the lane has since moved on to other work.
            var holders = names.Candidates(lease.MachineId, lease.LaneId);
            return holders.Length == 0 || !holders.All(r => Contradicts(r, lease));
        }).ToArray();
        // One slot runs one lane. Of two projects' leases on it the newest holds it, or both boards would show its output.
        string LeaseSlot(FleetTaskLeaseView lease) => SlotKey(lease.MachineId, names.SlotOf(lease));
        var liveLeases = held.GroupBy(LeaseSlot, StringComparer.OrdinalIgnoreCase).SelectMany(slot =>
        {
            var holder = NewestLease(slot, l => Utc(l.ExpiresAt) > utcNow);
            return holder is null ? slot : slot.Where(l => l.ProjectId == holder.ProjectId);
        }).ToArray();
        var replaced = left.Select(m => SlotKey(m.Old.MachineId, m.Old.SlotId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        replaced.ExceptWith(liveLeases.Select(l => SlotKey(l.MachineId, l.LaneId)));

        var settled = new Settled(
            current,
            kept.Where(e => !Moved(e) && !e.OutputIsOld).Select(e => (WithCard(e), e.Report is null ? PreviewProject(e.Preview, liveLeases) : e.ProjectId)).ToArray(),
            liveLeases,
            replaced,
            occupied,
            names,
            assignments.Select(a => a with { LaneId = names.SlotOf(a.MachineName, a.LaneId, a.TaskId), StatedLane = a.LaneId }).ToArray(),
            leases,
            // A first line that states a card dates it like an id does.
            parsed.Select(p => p.Report is { HasHeader: true, TaskId: int stated } && !p.Preview.TaskIdSent
                ? p.Preview with { TaskId = stated, TaskIdAt = p.Preview.CapturedAt } : p.Preview).ToArray());
        var observed = machines.Where(m => !m.IsVm).Select(m => new PcSlots(m, settled, id => CardProject(id), machineProjects, utcNow).Machine).ToArray();
        return settled with { Lanes = [.. current.Select(l => l with { Report = WithInventory(l.Report) })] };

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
                var kinds = machines.Where(m => StationLogic.Same(m.Name, claim.MachineName)).Select(m => m.IsVm).Distinct().ToArray();
                var lease = leases.FirstOrDefault(l => l.TaskId == claim.TaskId && StationLogic.Same(l.LaneId, claim.LaneId)
                    && StationLogic.Same(FleetSlotId.Name(l.MachineId), claim.MachineName));
                if (lease is not null) yield return claim with { MachineName = FleetSlotId.Machine(lease.MachineId) };
                else if (kinds.Length < 2) yield return claim with { MachineName = (kinds is [true] ? "vm:" : "pc:") + claim.MachineName };
            }
        }

        // The card of a preview that did not send it is settled against the same dated evidence as in the store, which may
        // not have known all of it. Output on a card that is newer than the slot's lease is a lane of its own.
        (FleetWorkPreviewView Preview, FleetLaneReport? Report) Dated(FleetWorkPreviewView preview, FleetLaneReport? report)
        {
            var captured = Utc(preview.CapturedAt);
            if (!preview.TaskIdSent && preview.TaskIdAt is DateTime sentAt && report?.HasHeader != true)
            {
                bool OnSlot(string machineId, string laneId, int card) => FleetSlotId.Same(machineId, laneId, preview.MachineId, preview.LaneId)
                    || report is not null && everyName.Means(report, machineId, laneId, card);
                var card = FleetSlotCard.At(
                    [new(Utc(sentAt), FleetSlotSource.Sent, preview.TaskId),
                    .. leases.Where(l => OnSlot(l.MachineId, l.LaneId, l.TaskId))
                        .Select(l => new FleetSlotEvidence(Utc(l.AcquiredAt), FleetSlotSource.Lease, l.TaskId, Utc(l.ExpiresAt))),
                    .. assignments.Where(a => a.StartKnown && OnSlot(a.MachineName, a.LaneId, a.TaskId))
                        .Select(a => new FleetSlotEvidence(a.AssignedAt, FleetSlotSource.Claim, a.TaskId)),
                    .. beats.Where(b => OnSlot(b.MachineId, b.Lane, b.Card)).Select(b => new FleetSlotEvidence(b.At, FleetSlotSource.Heartbeat, b.Card))],
                    captured);
                preview = preview with { TaskId = card.TaskId ?? card.HolderTaskId, TaskIdAt = card.SentAt ?? card.HolderAt };
                report = Parse(preview);
            }
            if (report is null && (preview.CardCleared || CardProject(preview.TaskId) is not null)
                && (preview.TaskIdAt ?? (preview.TaskIdSent ? captured : null)) is DateTime known
                && SlotLease(preview, leases) is { } lease && lease.TaskId != preview.TaskId && Utc(lease.AcquiredAt) < Utc(known))
                report = PlainReport(preview, preview.LaneId);
            return (preview, report);
        }

        // The newer heartbeat that gave the slot of a current preview another card, when the boards do not draw it by themselves.
        Beat? HandedOver(Entry entry, bool moved)
        {
            var (preview, report) = (entry.Preview, entry.Report);
            var captured = Utc(preview.CapturedAt);
            if (moved || !InWindow(captured, utcNow)) return null;
            bool OnSlot(string machineId, string laneId, int? card) => FleetSlotId.Same(machineId, laneId, preview.MachineId, preview.LaneId)
                || report is not null && settledNames.Means(report, machineId, laneId, card);
            if (NewestLease(leases, l => OnSlot(l.MachineId, l.LaneId, l.TaskId) && Utc(l.ExpiresAt) > utcNow) is not null) return null;
            var beat = beats.Where(b => b.At > captured && utcNow - b.At <= FleetBoardComposer.QuietAfter && OnSlot(b.MachineId, b.Lane, b.Card)).MaxBy(b => b.At);
            if (beat is null || (report is null ? PlainCard(preview, beat.Card) : report.TaskId) is not int shown || shown == beat.Card) return null;
            if (beat.Current && (report is null || utcNow - captured > FleetBoardComposer.QuietAfter)) return null;
            return NewestAssignment(assignments, a => a.StartKnown && OnSlot(a.MachineName, a.LaneId, a.TaskId)) is { } next
                && next.TaskId != beat.Card && next.AssignedAt > beat.At ? null : beat;
        }

        // True when the sender said that the lane has no card and no heartbeat of this lane came later that could know better.
        bool ClearedSince(FleetWorkPreviewView preview, FleetLaneReport report) => preview.CardCleared && (preview.TaskIdSent
            || !beats.Any(b => b.At >= Utc(preview.TaskIdAt!.Value) && (FleetSlotId.Same(b.MachineId, b.Lane, preview.MachineId, preview.LaneId)
                || everyName.Means(report, b.MachineId, b.Lane, b.Card))));

        FleetTaskLeaseView? SlotLease(FleetWorkPreviewView preview, IReadOnlyList<FleetTaskLeaseView> from) =>
            NewestLease(from, l => SameMachine(l.MachineId, preview.MachineId)
                && StationLogic.Same(l.LaneId, preview.LaneId) && Utc(l.ExpiresAt) > utcNow);

        // The project a preview's text belongs to, or null when the evidence is missing or contradicts itself.
        int? PreviewProject(FleetWorkPreviewView preview, IReadOnlyList<FleetTaskLeaseView> from, FleetLaneReport? report = null)
        {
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

        // The card a fresh heartbeat gives for this preview's slot. The heartbeat has no start time, so one sent after the
        // capture may already be about the next lane: soon after, a stored card of another project makes it unsure,
        // and later on it says nothing about the preview. One sent before the capture loses to what is known since.
        (int? Card, bool Unsure) BeatOn(FleetWorkPreviewView preview, FleetLaneReport? report)
        {
            var beat = beats.Where(b => (FleetSlotId.Same(b.MachineId, b.Lane, preview.MachineId, preview.LaneId)
                    || report is not null && everyName.Means(report, b.MachineId, b.Lane, b.Card))
                && utcNow - b.At <= FleetBoardComposer.QuietAfter).MaxBy(b => b.At);
            if (beat is null) return (null, false);
            var card = beat.Card;
            if (preview.TaskId == card) return (card, false);
            var (sampled, captured) = (beat.At, Utc(preview.CapturedAt));
            if (sampled - captured > FleetBoardComposer.QuietAfter) return (null, false);
            var otherStored = CardProject(preview.TaskId) is int stored && stored != CardProject(card);
            if (sampled < captured)
            {
                var claimedSince = NewestAssignment(assignments, a => Here(a, preview, report) && a.AssignedAt <= captured)
                    is { StartKnown: true } claim && claim.AssignedAt > sampled && claim.TaskId != card;
                return otherStored || claimedSince ? (null, false) : (card, false);
            }
            if (sampled == captured) return (card, false);
            if (otherStored) return (null, true);
            // The card already assigned to the slot at the capture is what this preview is about.
            return NewestAssignment(assignments, a => Here(a, preview, report) && a.AssignedAt <= captured) is { } before
                && before.ProjectId != CardProject(card) ? (null, false) : (card, false);
        }

        bool Here(FleetSlotAssignment a, FleetWorkPreviewView preview, FleetLaneReport? report) =>
            SameMachine(a.MachineName, preview.MachineId) && StationLogic.Same(a.LaneId, preview.LaneId)
            || report is not null && everyName.Means(report, a.MachineName, a.LaneId, a.TaskId);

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
            FleetBoardComposer.CardInText(preview) is int text && CardProject(text) is not null ? text : null;

        // True when the slot was given to different work after this preview was captured.
        bool StartedLater(Entry entry, bool moved)
        {
            var (preview, report) = (entry.Preview, entry.Report);
            var captured = Utc(preview.CapturedAt);
            var late = utcNow - captured > FleetBoardComposer.QuietAfter;
            bool OnSlot(string machineId, string laneId, int? card) =>
                SameMachine(machineId, preview.MachineId) && StationLogic.Same(laneId, preview.LaneId)
                || report is not null && !moved && settledNames.Means(report, machineId, laneId, card);

            var held = NewestLease(leases, l => OnSlot(l.MachineId, l.LaneId, l.TaskId) && Utc(l.ExpiresAt) > utcNow);
            if (held is { } lease)
            {
                var card = report is null ? PlainCard(preview, lease.TaskId) : report.TaskId;
                // Renewing keeps the acquisition time, so a later one is a new run even on the same card and engine.
                // A plain preview of that card is still a picture of it. The composer reads no pull request from it.
                if (Utc(lease.AcquiredAt) > captured && (report is not null || lease.TaskId != card)) return true;
                var otherWork = report is null ? card is not null && lease.TaskId != card : Contradicts(report, lease);
                if (late && otherWork && FleetBoardComposer.IsActiveLease(lease, utcNow)) return true;
                // One board would draw the leased card with the text that was sent for another.
                if (report is null && otherWork && CardProject(card) == CardProject(lease.TaskId)) return true;
            }
            // A card claimed since then starts a new run too. Without a claim time it may only have been edited.
            // Output from before the claim shows the previous run, whatever its format.
            else if (NewestAssignment(assignments, a => !a.FromHeartbeat && OnSlot(a.MachineName, a.LaneId, a.TaskId))
                is { StartKnown: true } claim && claim.AssignedAt > captured
                && claim.TaskId != (report is null ? PlainCard(preview, claim.TaskId) : report.TaskId)) return true;

            // The board of a project draws the lane with a newer heartbeat's card, so text about another of its cards goes.
            // The board of another project does not draw that lane, and may keep the text.
            if (report is null) return held is null && machines.Any(m => !m.IsVm && SameMachine(m.Name, preview.MachineId)
                && StationLogic.Same(BeatLane(m), preview.LaneId)
                && BeatCard(m, id => CardProject(id)) is int now && PlainCard(preview, now) is int shown && shown != now
                && CardProject(shown) == CardProject(now)
                && m.SampleAt is DateTimeOffset seen && seen.UtcDateTime > captured && utcNow - seen.UtcDateTime <= FleetBoardComposer.QuietAfter
                && !(NewestAssignment(assignments, a => OnSlot(a.MachineName, a.LaneId, a.TaskId)) is { StartKnown: true } next
                    && next.TaskId != now && next.AssignedAt > seen.UtcDateTime));

            // A heartbeat has no start time, so it only replaces a report that already went quiet or moved away.
            return (late || moved) && machines.Any(m => !m.IsVm
                && BeatCard(m, id => CardProject(id)) is int beat && beat != report.TaskId
                && m.SampleAt is DateTimeOffset at && at.UtcDateTime > captured
                && utcNow - at.UtcDateTime <= FleetBoardComposer.QuietAfter
                && m.WorktreeBranch is string lane && OnSlot(m.Name, lane, beat));
        }

        // Once a report is late, a newer inventory entry for its lane knows the current pull request better. Output that
        // names none takes it at any time. PcSlots has dropped the entries that are older than the lane's card.
        FleetLaneReport WithInventory(FleetLaneReport report)
        {
            var unnamed = report is { IsPlain: true, PullNumber: null };
            if (IsFresh(report, utcNow) && !unnamed) return report;
            var machine = observed.FirstOrDefault(m => !m.IsVm && SameMachine(m.Key, report.MachineId));
            if (machine is null || !unnamed && machine.InventoryAt is DateTimeOffset at && at.UtcDateTime <= report.CapturedAt) return report;
            var lane = machine.Lanes.FirstOrDefault(l => StationLogic.Same(l.Name, report.SlotId))
                ?? machine.Lanes.FirstOrDefault(l => StationLogic.Same(l.Name, report.LaneName)
                    && ReferenceEquals(report, statedNames.InInventory(machine, l.Name,
                        BeatCard(machine, id => CardProject(id)), leases, out _)));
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

    /// <summary>The machine and slot a card was claimed for, or null when the claim is old or does not tell which machine it means.</summary>
    internal FleetSlotAssignment? ClaimOf(int taskId) => claims.FirstOrDefault(c => c.TaskId == taskId && !c.FromHeartbeat);

    /// <summary>The slot a card was claimed for, which the claim may give by lane name.</summary>
    internal string ClaimedSlot(TaskItem task) => ClaimOf(task.Id)?.LaneId ?? FleetBoardComposer.LaneFrom(task);

    /// <summary>This project's cards for one slot, from claims and from heartbeats that a sibling lane has since overwritten, newest first.</summary>
    internal IEnumerable<FleetSlotAssignment> ClaimsOn(string machineId, string laneId) => claims
        .Where(c => FleetSlotId.Same(c.MachineName, c.LaneId, machineId, laneId))
        .OrderByDescending(c => c.AssignedAt).ThenByDescending(c => c.TaskId);

    public IEnumerable<FleetLaneReport> For(TeamMachine machine) =>
        Current.Where(r => SameMachine(r.MachineId, machine.Key));

    /// <summary>True when lanes of any project report from this PC, so process counts are not turned into lanes.</summary>
    public bool Reports(TeamMachine machine) =>
        Current.Concat(elsewhere).Any(r => SameMachine(r.MachineId, machine.Key));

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
    public string SlotOf(string machineId, string laneId) => SlotKey(machineId, SlotIdOf(machineId, laneId));

    public string SlotIdOf(string machineId, string laneId) => Find(machineId, laneId)?.SlotId
        ?? namedSlots.GetValueOrDefault(SlotKey(machineId, laneId)) ?? laneId;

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
        // A card sent as an id, or its absence, is what the sender means. A first line about another card is left over, so
        // nothing in it but the lane's name says anything about this work.
        if (header?.TaskId is int stated && preview.TaskIdSent && stated != preview.TaskId)
            header = summary is not null ? null : new(preview.MachineId, preview.LaneId, header.LaneName, null, null, null, null, null, null, captured, HasHeader: false);
        // A header for another lane is this lane's own output, left first by a cut tail.
        var report = header is null || summary is not null && !StationLogic.Same(summary.LaneName, header.LaneName)
            ? summary
            : header with { ProjectId = header.ProjectId ?? summary?.ProjectId };
        if (report is null)
            return preview.LaneName is string known && !StationLogic.Same(known, preview.LaneId) ? PlainReport(preview, known) : null;
        // A card kept from an earlier update counts when it is known when it was sent. Otherwise it can be the previous lane's.
        var card = preview.TaskIdSent ? preview.TaskId ?? report.TaskId
            : report.TaskId ?? (report.HasHeader || preview.TaskIdAt is null ? null : preview.TaskId);
        return report with
        {
            PullUrl = OwnPullUrl(preview, report.PullNumber),
            TaskId = card,
            CardCleared = card is null && preview.CardCleared,
            NamedSince = NamedSince(preview, report.LaneName)
        };
    }

    /// <summary>Output without a header or summary, from a lane whose name is known from before.</summary>
    private static FleetLaneReport PlainReport(FleetWorkPreviewView preview, string laneName)
    {
        string? url = null;
        var pull = new[] { preview.SummaryText, preview.TerminalTail, preview.DiffSummary }
            .Select(t => t is not null && FleetBoardComposer.TryPull(t, out var number, out url) ? number : (int?)null).FirstOrDefault(n => n is not null);
        return new(preview.MachineId, preview.LaneId, laneName, null, pull, null,
            preview.TaskIdSent || preview.TaskIdAt is not null ? preview.TaskId : null, null, null, Utc(preview.CapturedAt), HasHeader: false, PullUrl: pull is null ? null : url)
        {
            IsPlain = true, CardCleared = preview.CardCleared, NamedSince = NamedSince(preview, laneName)
        };
    }

    private static DateTime? NamedSince(FleetWorkPreviewView preview, string laneName) =>
        StationLogic.Same(preview.LaneName, laneName) && preview.LaneNameSince is DateTime since ? Utc(since) : null;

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
